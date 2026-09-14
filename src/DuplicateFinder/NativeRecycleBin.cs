using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32.SafeHandles;

namespace DuplicateFinder;

public interface IRecycleBin
{
    Task<IReadOnlyList<RecycleResult>> RecycleAsync(
        IReadOnlyList<string> paths, CancellationToken cancellationToken);
}

public record RecycleResult(string Path, bool Success, string? Error, bool Recycled = true);

/// <summary>
/// Batches Windows Shell operations on a dedicated STA. Windows must warn before
/// any permanent-delete fallback; this adapter never approves that warning.
/// </summary>
public sealed class NativeRecycleBin : IRecycleBin
{
    private const int Ok = 0;
    private const int Abort = unchecked((int)0x80004004);
    private const int Fail = unchecked((int)0x80004005);
    private const int NotSupported = unchecked((int)0x80070032);
    private const uint RecycleIfPossible = 0x80;
    private const uint FileSystemPath = 0x80058000;
    private static readonly Guid ShellItemId = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");
    private static readonly Guid FileOperationId = new("3ad05575-8857-4850-9277-11b85bdb8e09");

    public Task<IReadOnlyList<RecycleResult>> RecycleAsync(
        IReadOnlyList<string> paths, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(paths);
        var snapshot = paths.ToArray();
        if (snapshot.Length == 0)
            return Task.FromResult<IReadOnlyList<RecycleResult>>(Array.Empty<RecycleResult>());

        if (!OperatingSystem.IsWindowsVersionAtLeast(6, 2))
            return Task.FromResult<IReadOnlyList<RecycleResult>>(snapshot.Select(path =>
                new RecycleResult(path, false, "Recycle Bin operations require Windows 8 or later.")).ToArray());

        if (cancellationToken.IsCancellationRequested)
            return Task.FromResult<IReadOnlyList<RecycleResult>>(snapshot.Select(path =>
                new RecycleResult(path, false, "Canceled before recycling started.")).ToArray());

        return StartWindowsThread(snapshot, cancellationToken);
    }

    [SupportedOSPlatform("windows6.2")]
    private static Task<IReadOnlyList<RecycleResult>> StartWindowsThread(
        string[] paths, CancellationToken cancellationToken)
    {
        var completion = new TaskCompletionSource<IReadOnlyList<RecycleResult>>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                completion.TrySetResult(RunBatch(paths, cancellationToken));
            }
            catch (Exception ex)
            {
                completion.TrySetResult(paths.Select(path =>
                    new RecycleResult(path, false, $"Recycle adapter failed: {ex.Message}")).ToArray());
            }
        })
        {
            IsBackground = true,
            Name = "DuplicateFinder.RecycleBin.STA"
        };
        try
        {
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        catch (Exception ex)
        {
            completion.TrySetResult(paths.Select(path =>
                new RecycleResult(path, false, $"Cannot start recycle worker: {ex.Message}")).ToArray());
        }
        return completion.Task;
    }

    [SupportedOSPlatform("windows6.2")]
    private static IReadOnlyList<RecycleResult> RunBatch(string[] paths, CancellationToken token)
    {
        var entries = paths.Select(path => new Entry(path)).ToArray();
        var selected = new Dictionary<string, Entry>(StringComparer.OrdinalIgnoreCase);
        var shellItems = new List<IShellItem>();
        IFileOperation? operation = null;
        ProgressSink? sink = null;
        uint cookie = 0;
        bool advised = false;
        bool initialized = false;
        string unfinishedReason = "Skipped: Windows did not confirm completion for this file.";

        try
        {
            // S_FALSE is also a successful initialization that must be balanced.
            Marshal.ThrowExceptionForHR(CoInitializeEx(IntPtr.Zero, 0x2));
            initialized = true;
            foreach (var entry in entries)
            {
                if (token.IsCancellationRequested)
                {
                    entry.Error = "Canceled before the file was queued.";
                    continue;
                }
                try
                {
                    var canonical = ValidatePath(entry.Path);
                    if (!selected.TryAdd(canonical, entry))
                        entry.Error = "Skipped: the same file path was already selected in this batch.";
                    else
                        entry.CanonicalPath = canonical;
                }
                catch (Exception ex)
                {
                    entry.Error = $"Cannot recycle this path: {ex.Message}";
                }
            }

            if (selected.Count == 0)
                return Results(entries, unfinishedReason);

            var operationType = Type.GetTypeFromCLSID(FileOperationId, throwOnError: true)!;
            operation = (IFileOperation)Activator.CreateInstance(operationType)!;
            sink = new ProgressSink(selected, token);

            // WANTNUKEWARNING overrides NOCONFIRMATION for permanent deletion.
            // The application confirms recycling; only the user may approve a native nuke warning.
            const uint flags =
                0x0004 |     // FOF_SILENT
                0x0010 |     // FOF_NOCONFIRMATION (recycling already confirmed in the app)
                0x0040 |     // FOF_ALLOWUNDO
                0x0400 |     // FOF_NOERRORUI
                0x1000 |     // FOF_NORECURSION
                0x2000 |     // FOF_NO_CONNECTED_ELEMENTS
                0x4000 |     // FOF_WANTNUKEWARNING
                0x00080000 | // FOFX_RECYCLEONDELETE
                0x00100000 | // FOFX_EARLYFAILURE
                0x20000000;  // FOFX_ADDUNDORECORD
            Marshal.ThrowExceptionForHR(operation.SetOperationFlags(flags));
            Marshal.ThrowExceptionForHR(operation.Advise(sink, out cookie));
            advised = true;

            foreach (var entry in selected.Values)
            {
                if (token.IsCancellationRequested)
                {
                    entry.Error = "Canceled before the file was queued.";
                    continue;
                }
                try
                {
                    ValidatePath(entry.CanonicalPath!);
                    entry.IdentityHandle = OpenIdentityHandle(entry.CanonicalPath!);
                    entry.Identity = ReadIdentity(entry.IdentityHandle);
                    var iid = ShellItemId;
                    Marshal.ThrowExceptionForHR(SHCreateItemFromParsingName(
                        entry.CanonicalPath!, IntPtr.Zero, ref iid, out var item));
                    shellItems.Add(item);
                    if (token.IsCancellationRequested)
                    {
                        entry.Error = "Canceled before the file was queued.";
                        continue;
                    }
                    Marshal.ThrowExceptionForHR(operation.DeleteItem(item, IntPtr.Zero));
                    entry.Queued = true;
                }
                catch (Exception ex)
                {
                    entry.Error = $"Could not queue recycling: {ex.Message}";
                }
            }

            if (token.IsCancellationRequested)
                unfinishedReason = "Canceled before queued operations were performed.";
            else if (entries.Any(entry => entry.Queued))
            {
                var result = operation.PerformOperations();
                var abortedResult = operation.GetAnyOperationsAborted(out var aborted);
                if (sink.StopReason is not null)
                    unfinishedReason = $"Skipped: batch stopped. {sink.StopReason}";
                else if (token.IsCancellationRequested)
                    unfinishedReason = "Canceled before this file completed.";
                else if (result < 0)
                    unfinishedReason = $"Batch failed (HRESULT 0x{result:X8}); no completion was confirmed.";
                else if (abortedResult < 0 || aborted)
                    unfinishedReason = "Skipped or aborted by Windows; no completion was confirmed.";
            }
        }
        catch (Exception ex)
        {
            unfinishedReason = $"Recycle batch failed: {ex.Message}";
        }
        finally
        {
            // All RCWs and the COM apartment belong to this worker, not the caller.
            if (operation is not null && advised)
            {
                try { operation.Unadvise(cookie); }
                catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("Unadvise failed: {0}", ex); }
            }
            ReleaseComObject(operation);
            foreach (var item in shellItems)
                ReleaseComObject(item);
            foreach (var entry in entries)
                entry.IdentityHandle?.Dispose();
            GC.KeepAlive(sink);
            if (initialized)
                CoUninitialize();
        }
        return Results(entries, unfinishedReason);
    }

    private static IReadOnlyList<RecycleResult> Results(Entry[] entries, string unfinishedReason) =>
        entries.Select(entry => new RecycleResult(
            entry.Path, entry.Success, entry.Success ? null : entry.Error ?? unfinishedReason, entry.Recycled)).ToArray();

    [SupportedOSPlatform("windows6.2")]
    private static SafeFileHandle OpenIdentityHandle(string path)
    {
        // Sharing delete allows the Shell operation while retaining this handle pins
        // the original file identity against reuse until the batch is reconciled.
        var handle = CreateFileW(path, 0x0080, 0x0007, IntPtr.Zero, 3,
            0x00200000 | 0x02000000, IntPtr.Zero);
        if (!handle.IsInvalid)
            return handle;
        var error = Marshal.GetLastWin32Error();
        handle.Dispose();
        throw new Win32Exception(error, "Cannot open the selected file for identity validation.");
    }

    [SupportedOSPlatform("windows6.2")]
    private static FileIdentity ReadIdentity(SafeFileHandle handle)
    {
        if (GetFileType(handle) != 1)
            throw new NotSupportedException("The selected handle is not a disk file.");
        if (!GetFileAttributeTagInfo(handle, 9, out var attributes,
                (uint)Marshal.SizeOf<NativeFileAttributeTagInfo>()))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Cannot verify file handle attributes.");
        if ((attributes.FileAttributes &
                (uint)(FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new NotSupportedException("The selected handle is a directory or reparse point.");
        if (!GetFileIdInfo(handle, 18, out var identity, (uint)Marshal.SizeOf<NativeFileIdInfo>()))
            throw new Win32Exception(Marshal.GetLastWin32Error(),
                "Cannot obtain a stable 128-bit file identity; recycling is unsupported for this path.");
        return new FileIdentity(identity.VolumeSerialNumber, identity.FileIdLow, identity.FileIdHigh);
    }

    private static string ValidatePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            throw new NotSupportedException("Only fully qualified local file paths are supported.");
        var canonical = Path.GetFullPath(path);
        if (canonical.Length < 3 || !char.IsAsciiLetter(canonical[0]) ||
            canonical[1] != ':' || canonical[2] != '\\' || canonical.AsSpan(2).Contains(':'))
            throw new NotSupportedException("Network, device, Shell namespace, and alternate stream paths are unsupported.");
        if ((File.GetAttributes(canonical) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new NotSupportedException("Directories and reparse-point files cannot be recycled by this adapter.");
        for (var parent = Path.GetDirectoryName(canonical);
             !string.IsNullOrEmpty(parent);
             parent = Path.GetDirectoryName(parent))
        {
            if ((File.GetAttributes(parent) & FileAttributes.ReparsePoint) != 0)
                throw new NotSupportedException("Paths beneath reparse-point directories are unsupported.");
        }
        return canonical;
    }

    [SupportedOSPlatform("windows")]
    private static void ReleaseComObject(object? instance)
    {
        if (instance is null)
            return;
        try
        {
            if (Marshal.IsComObject(instance))
                Marshal.ReleaseComObject(instance);
        }
        catch (Exception ex) { System.Diagnostics.Trace.TraceWarning("COM teardown failed: {0}", ex); }
    }

    internal readonly record struct FileIdentity(ulong Volume, ulong Low, ulong High);

    internal sealed class Entry(string path)
    {
        public string Path { get; } = path;
        public string? CanonicalPath { get; set; }
        public string? Error { get; set; }
        public SafeFileHandle? IdentityHandle { get; set; }
        public FileIdentity? Identity { get; set; }
        public bool Queued { get; set; }
        public bool PreApproved { get; set; }
        public bool Vetoed { get; set; }
        public bool Success { get; set; }
        public bool Recycled { get; set; }
    }

    [ComVisible(true)]
    [ClassInterface(ClassInterfaceType.None)]
    [SupportedOSPlatform("windows6.2")]
    public sealed class ProgressSink : IFileOperationProgressSink
    {
        private readonly Dictionary<string, Entry> selected;
        private readonly CancellationToken token;
        internal string? StopReason { get; private set; }

        internal ProgressSink(Dictionary<string, Entry> selected, CancellationToken token)
        {
            this.selected = selected;
            this.token = token;
        }

        private int Stop(string reason, int hresult = Abort)
        {
            StopReason ??= reason;
            return hresult;
        }

        private Entry? FindEntry(IntPtr pointer)
        {
            if (pointer == IntPtr.Zero)
                return null;
            object? wrapper = null;
            IntPtr text = IntPtr.Zero;
            try
            {
                wrapper = Marshal.GetObjectForIUnknown(pointer);
                var shellItem = (IShellItem)wrapper;
                Marshal.ThrowExceptionForHR(shellItem.GetDisplayName(FileSystemPath, out text));
                var path = Marshal.PtrToStringUni(text);
                return path is not null && selected.TryGetValue(Path.GetFullPath(path), out var entry)
                    ? entry : null;
            }
            finally
            {
                if (text != IntPtr.Zero)
                    Marshal.FreeCoTaskMem(text);
                ReleaseComObject(wrapper);
            }
        }

        public int StartOperations() => token.IsCancellationRequested ? Abort : Ok;
        public int FinishOperations(int hrResult) => Ok;

        public int PreDeleteItem(uint dwFlags, IntPtr psiItem)
        {
            Entry? entry = null;
            try
            {
                entry = FindEntry(psiItem);
                if (entry is null || !entry.Queued)
                    return Stop("Windows attempted an operation on an unselected item.");
                entry.Vetoed = true;
                if (token.IsCancellationRequested)
                {
                    entry.Error = "Canceled before deleting this file.";
                    return Stop(entry.Error);
                }
                ValidatePath(entry.CanonicalPath!);
                using (var current = OpenIdentityHandle(entry.CanonicalPath!))
                {
                    if (entry.Identity is null || ReadIdentity(current) != entry.Identity.Value)
                    {
                        entry.Error = "The selected file was replaced after queuing; deletion was vetoed.";
                        return Stop(entry.Error, Fail);
                    }
                }
                if (token.IsCancellationRequested)
                {
                    entry.Error = "Canceled during pre-delete identity validation.";
                    return Stop(entry.Error);
                }
                if ((dwFlags & RecycleIfPossible) == 0)
                {
                    entry.Error = "Permanent deletion was requested by Windows and was vetoed.";
                    return Stop(entry.Error, NotSupported);
                }

                entry.PreApproved = true;
                entry.Vetoed = false;
                return Ok;
            }
            catch (Exception ex)
            {
                var error = $"Pre-delete validation failed; the operation was vetoed. {ex.Message}";
                if (entry is not null)
                    entry.Error = error;
                return Stop(error, Fail);
            }
        }

        public int PostDeleteItem(uint dwFlags, IntPtr psiItem, int hrDelete, IntPtr psiNewlyCreated)
        {
            try
            {
                var entry = FindEntry(psiItem);
                if (entry is null)
                    return Stop("Windows reported an unexpected delete completion.", Fail);

                // Shell may return COPYENGINE_S_DONT_PROCESS_CHILDREN for a recycled
                // file. A non-null destination confirms recycling; not every success
                // status without a destination confirms deletion (for example, skip).
                if (entry.Queued && entry.PreApproved && !entry.Vetoed &&
                    hrDelete >= 0 && hrDelete != 1 &&
                    (psiNewlyCreated != IntPtr.Zero || hrDelete == Ok) &&
                    (dwFlags & RecycleIfPossible) != 0)
                {
                    entry.Success = true;
                    entry.Recycled = psiNewlyCreated != IntPtr.Zero;
                    entry.Error = null;
                }
                else
                {
                    entry.Error ??= $"Recycling was not confirmed (HRESULT 0x{hrDelete:X8}).";
                }
                return token.IsCancellationRequested ? Abort : Ok;
            }
            catch (Exception)
            {
                return Stop("Delete completion could not be verified.", Fail);
            }
        }

        public int PreRenameItem(uint flags, IntPtr item, string? name) => Abort;
        public int PostRenameItem(uint flags, IntPtr item, string? name, int result, IntPtr created) => Ok;
        public int PreMoveItem(uint flags, IntPtr item, IntPtr destination, string? name) => Abort;
        public int PostMoveItem(uint flags, IntPtr item, IntPtr destination, string? name, int result, IntPtr created) => Ok;
        public int PreCopyItem(uint flags, IntPtr item, IntPtr destination, string? name) => Abort;
        public int PostCopyItem(uint flags, IntPtr item, IntPtr destination, string? name, int result, IntPtr created) => Ok;
        public int PreNewItem(uint flags, IntPtr destination, string? name) => Abort;
        public int PostNewItem(uint flags, IntPtr destination, string? name, string? template, uint attributes, int result, IntPtr created) => Ok;
        public int UpdateProgress(uint total, uint soFar) => token.IsCancellationRequested ? Abort : Ok;
        public int ResetTimer() => Ok;
        public int PauseTimer() => Ok;
        public int ResumeTimer() => Ok;
    }

    // Preserve every native vtable slot in its SDK order, including unused methods.
    // https://github.com/microsoft/win32metadata/blob/main/generation/WinSDK/RecompiledIdlHeaders/um/ShObjIdl_core.idl
    [ComImport, Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise(IFileOperationProgressSink sink, out uint cookie);
        [PreserveSig] int Unadvise(uint cookie);
        [PreserveSig] int SetOperationFlags(uint flags);
        [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string message);
        [PreserveSig] int SetProgressDialog(IntPtr dialog);
        [PreserveSig] int SetProperties(IntPtr properties);
        [PreserveSig] int SetOwnerWindow(IntPtr owner);
        [PreserveSig] int ApplyPropertiesToItem(IShellItem item);
        [PreserveSig] int ApplyPropertiesToItems(IntPtr items);
        [PreserveSig] int RenameItem(IShellItem item, [MarshalAs(UnmanagedType.LPWStr)] string name, IntPtr sink);
        [PreserveSig] int RenameItems(IntPtr items, [MarshalAs(UnmanagedType.LPWStr)] string name);
        [PreserveSig] int MoveItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? name, IntPtr sink);
        [PreserveSig] int MoveItems(IntPtr items, IShellItem destination);
        [PreserveSig] int CopyItem(IShellItem item, IShellItem destination, [MarshalAs(UnmanagedType.LPWStr)] string? name, IntPtr sink);
        [PreserveSig] int CopyItems(IntPtr items, IShellItem destination);
        [PreserveSig] int DeleteItem(IShellItem item, IntPtr sink);
        [PreserveSig] int DeleteItems(IntPtr items);
        [PreserveSig] int NewItem(IShellItem destination, uint attributes, [MarshalAs(UnmanagedType.LPWStr)] string name, [MarshalAs(UnmanagedType.LPWStr)] string? template, IntPtr sink);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool aborted);
    }

    [ComImport, Guid("43826d1e-e718-42ee-bc55-a1e261c37bfe")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItem
    {
        [PreserveSig] int BindToHandler(IntPtr context, ref Guid handler, ref Guid iid, out IntPtr result);
        [PreserveSig] int GetParent(out IShellItem parent);
        [PreserveSig] int GetDisplayName(uint kind, out IntPtr name);
        [PreserveSig] int GetAttributes(uint mask, out uint attributes);
        [PreserveSig] int Compare(IShellItem other, uint hint, out int order);
    }

    [ComVisible(true), Guid("04b0f1a7-9490-44bc-96e1-4296a31252e2")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    public interface IFileOperationProgressSink
    {
        [PreserveSig] int StartOperations();
        [PreserveSig] int FinishOperations(int hrResult);
        [PreserveSig] int PreRenameItem(uint flags, IntPtr item, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostRenameItem(uint flags, IntPtr item, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IntPtr created);
        [PreserveSig] int PreMoveItem(uint flags, IntPtr item, IntPtr destination, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostMoveItem(uint flags, IntPtr item, IntPtr destination, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IntPtr created);
        [PreserveSig] int PreCopyItem(uint flags, IntPtr item, IntPtr destination, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostCopyItem(uint flags, IntPtr item, IntPtr destination, [MarshalAs(UnmanagedType.LPWStr)] string? name, int result, IntPtr created);
        [PreserveSig] int PreDeleteItem(uint dwFlags, IntPtr psiItem);
        [PreserveSig] int PostDeleteItem(uint dwFlags, IntPtr psiItem, int hrDelete, IntPtr psiNewlyCreated);
        [PreserveSig] int PreNewItem(uint flags, IntPtr destination, [MarshalAs(UnmanagedType.LPWStr)] string? name);
        [PreserveSig] int PostNewItem(uint flags, IntPtr destination, [MarshalAs(UnmanagedType.LPWStr)] string? name, [MarshalAs(UnmanagedType.LPWStr)] string? template, uint attributes, int result, IntPtr created);
        [PreserveSig] int UpdateProgress(uint total, uint soFar);
        [PreserveSig] int ResetTimer();
        [PreserveSig] int PauseTimer();
        [PreserveSig] int ResumeTimer();
    }

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern int CoInitializeEx(IntPtr reserved, uint apartment);

    [DllImport("ole32.dll", ExactSpelling = true)]
    private static extern void CoUninitialize();

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileIdInfo
    {
        public ulong VolumeSerialNumber;
        public ulong FileIdLow;
        public ulong FileIdHigh;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeFileAttributeTagInfo
    {
        public uint FileAttributes;
        public uint ReparseTag;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes,
        uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

    [DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern uint GetFileType(SafeFileHandle file);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileIdInfo(
        SafeFileHandle file, int informationClass, out NativeFileIdInfo information, uint size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileAttributeTagInfo(
        SafeFileHandle file, int informationClass, out NativeFileAttributeTagInfo information, uint size);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHCreateItemFromParsingName(
        [MarshalAs(UnmanagedType.LPWStr)] string path, IntPtr bindContext, ref Guid iid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItem item);
}
