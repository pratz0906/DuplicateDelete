using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DuplicateFinder;

public static class FileSafety
{
    private static readonly HashSet<string> ExcludedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Windows", "Program Files", "Program Files (x86)", "ProgramData", "$Recycle.Bin",
        "System Volume Information", "Recovery", ".git", "node_modules", "bin", "obj"
    };

    public static string[] NormalizeRoots(IEnumerable<string> roots)
    {
        var paths = roots.Select(NormalizeDirectory).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p.Length).ToArray();
        if (paths.Length is 0 or > 64)
            throw new AppException("Select between 1 and 64 folders. Scanning all drives is never implicit.");
        var result = new List<string>();
        foreach (var path in paths)
            if (!result.Any(parent => IsWithin(path, parent)))
                result.Add(path);
        return result.ToArray();
    }

    public static string NormalizeDirectory(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path))
            throw new AppException("A fully qualified local folder path is required.");
        var full = System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(path.Trim()));
        if (full.StartsWith(@"\\", StringComparison.Ordinal))
            throw new AppException("Network and device paths are not supported in this local-disk release.");
        if (!Directory.Exists(full))
            throw new AppException($"Folder does not exist: {full}");
        EnsureNoReparseAncestors(full);
        return full;
    }

    public static bool IsWithin(string path, string root)
    {
        var prefix = System.IO.Path.EndsInDirectorySeparator(root)
            ? root : root + System.IO.Path.DirectorySeparatorChar;
        return path.Equals(System.IO.Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase) ||
            path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsExcludedDirectory(string path, string dataDirectory) =>
        ExcludedNames.Contains(System.IO.Path.GetFileName(System.IO.Path.TrimEndingDirectorySeparator(path))) ||
        IsWithin(path, dataDirectory);

    public static bool IsPlaceholder(FileAttributes attributes) =>
        (attributes & (FileAttributes.Offline | (FileAttributes)0x40000 | (FileAttributes)0x400000)) != 0;

    public static void EnsureNoReparseAncestors(string path)
    {
        for (var current = new DirectoryInfo(path); current is not null; current = current.Parent)
            if ((current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new AppException($"Linked/reparse folders are not supported: {current.FullName}");
    }

    public static FileStream OpenStableRead(string path)
    {
        EnsureNoReparseAncestors(System.IO.Path.GetDirectoryName(path)!);
        var info = new FileInfo(path);
        if (!info.Exists || (info.Attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0 ||
            IsPlaceholder(info.Attributes))
            throw new IOException("File is missing, linked, or not locally available.");
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
            128 * 1024, FileOptions.SequentialScan);
    }

    public static string Identity(SafeFileHandle handle)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("This release requires Windows.");
        if (!GetFileInformationByHandle(handle, out var info))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        return $"{info.VolumeSerialNumber:X8}:{info.FileIndexHigh:X8}{info.FileIndexLow:X8}";
    }

    public static void ValidateSnapshot(FileSnapshot snapshot, FileStream stream)
    {
        var info = new FileInfo(snapshot.File.Path);
        if (Identity(stream.SafeFileHandle) != snapshot.Identity ||
            stream.Length != snapshot.File.Size ||
            info.LastWriteTimeUtc.ToString("O") != snapshot.File.ModifiedUtc)
            throw new IOException("File changed since it was reviewed. Rescan and create a new plan.");
    }

    public static bool ExpectedFileError(Exception ex) =>
        ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or AppException;

    public static void ValidateNewName(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new AppException("A filename is required.");
        var baseName = name.Split('.')[0];
        string[] reserved = ["CON", "PRN", "AUX", "NUL", "CLOCK$",
            "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
            "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"];
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name is "." or ".." ||
            name.EndsWith('.') || name.EndsWith(' ') ||
            name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0 ||
            reserved.Contains(baseName, StringComparer.OrdinalIgnoreCase))
            throw new AppException("Invalid Windows filename.");
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint Attributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime, LastAccessTime, LastWriteTime;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(SafeFileHandle handle, out ByHandleFileInformation information);
}
