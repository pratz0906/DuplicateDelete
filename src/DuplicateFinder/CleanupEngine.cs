using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace DuplicateFinder;

public sealed class CleanupEngine(Catalog catalog, IRecycleBin recycleBin, AppOptions options)
{
    public DeletionPlan CreatePlan(DeleteRequest request)
    {
        if (request.Mode is not ("recycle" or "permanent"))
            throw new AppException("Choose recycle or permanent deletion.");
        if (request.FileIds is null || request.FileIds.Length is 0 or > 5000)
            throw new AppException("Review between 1 and 5,000 files per cleanup job.");
        var ids = request.FileIds.Distinct().ToHashSet();
        var files = ids.Select(catalog.GetFile).ToArray();
        var keepers = new List<FileSnapshot>();
        foreach (var group in files.Where(f => f.ExactGroup is not null).GroupBy(f => f.ExactGroup))
        {
            var keeper = catalog.Group(group.First().Id).FirstOrDefault(f => !ids.Contains(f.Id));
            if (keeper is null)
                throw new AppException("At least one file must be retained in every exact-duplicate group.");
            keepers.Add(Snapshot(keeper));
        }
        var snapshots = files.Select(Snapshot).ToArray();
        var plan = new StoredPlan(Guid.NewGuid().ToString("N"), request.Mode, catalog.ActiveScan,
            "planned", snapshots, keepers.ToArray());
        catalog.SavePlan(plan);
        var warnings = new List<string>
        {
            "Files are revalidated before cleanup. A changed or locked file will be skipped.",
            "Cancellation does not undo operations that have already completed."
        };
        if (files.Any(f => f.ExactGroup is null))
            warnings.Add("Some selected files are not confirmed exact duplicates. Filename similarity is not proof; review them manually.");
        if (request.Mode == "recycle")
            warnings.Add("Recycle Bin does not immediately reclaim disk space. If recycling is unavailable, Windows may show a separate permanent-deletion warning. Cancel that warning to keep the file.");
        else warnings.Add("Permanent deletion cannot be undone and is not secure erasure.");
        return new(plan.Id, plan.Mode, files.Length, files.Sum(f => f.Size), files, warnings);
    }

    private static FileSnapshot Snapshot(FileRow file)
    {
        using var stream = FileSafety.OpenStableRead(file.Path);
        var snapshot = new FileSnapshot(file, FileSafety.Identity(stream.SafeFileHandle), file.ExactGroup);
        FileSafety.ValidateSnapshot(snapshot, stream);
        return snapshot;
    }

    public StoredPlan ValidatePlan(string id, string confirmation)
    {
        var plan = catalog.LoadPlan(id);
        if (plan.State != "planned" || plan.ScanId != catalog.ActiveScan)
            throw new AppException("Plan is already used or its catalog has changed. Review again.", 409);
        var required = plan.Mode == "permanent" ? "DELETE PERMANENTLY" : "RECYCLE";
        if (confirmation != required) throw new AppException($"Confirmation must be exactly: {required}");
        foreach (var file in plan.Files) _ = catalog.GetFile(file.File.Id);
        return plan;
    }

    public async Task Delete(StoredPlan plan, JobContext job)
    {
        var keeperHandles = new List<FileStream>();
        var succeeded = 0L;
        var finished = false;
        try
        {
            job.Report("validating", "Verifying and protecting retained copies", 0, plan.Files.Length, true);
            foreach (var keeper in plan.Keepers)
            {
                job.Token.ThrowIfCancellationRequested();
                var stream = FileSafety.OpenStableRead(keeper.File.Path);
                keeperHandles.Add(stream);
                FileSafety.ValidateSnapshot(keeper, stream);
                await VerifyHash(keeper, stream, job.Token);
            }
            // Retained copies stay open without write/delete sharing for the entire cleanup.
            long processed = 0;
            foreach (var batch in plan.Files.Chunk(plan.Mode == "recycle" ? 64 : 128))
            {
                job.Token.ThrowIfCancellationRequested();
                if (plan.Mode == "recycle")
                {
                    var ready = new List<(FileSnapshot Snapshot, long Item)>();
                    foreach (var file in batch)
                    {
                        job.Token.ThrowIfCancellationRequested();
                        try
                        {
                            using var stream = FileSafety.OpenStableRead(file.File.Path);
                            FileSafety.ValidateSnapshot(file, stream);
                            await VerifyHash(file, stream, job.Token);
                            var item = catalog.AddItem(job.Id, file.File.Path, "running");
                            ready.Add((file, item));
                        }
                        catch (Exception ex) when (FileSafety.ExpectedFileError(ex))
                        {
                            job.Error(file.File.Path, ex.Message);
                            processed++;
                        }
                    }
                    if (ready.Count > 0)
                    {
                        var results = await recycleBin.RecycleAsync(ready.Select(f => f.Snapshot.File.Path).ToArray(), job.Token);
                        var byPath = results.ToDictionary(r => r.Path, StringComparer.OrdinalIgnoreCase);
                        var outcomes = new List<ItemOutcome>();
                        foreach (var file in ready)
                        {
                            var result = byPath.GetValueOrDefault(file.Snapshot.File.Path);
                            var success = result?.Success == true;
                            var error = success
                                ? result!.Recycled ? null : "Permanently deleted after Windows confirmation; not in the Recycle Bin."
                                : result?.Error ?? "No confirmed outcome received from the Windows Shell.";
                            outcomes.Add(new(file.Item, success ? "completed" : "failed", error,
                                success ? file.Snapshot.File.Id : null));
                            if (!success) job.Error(file.Snapshot.File.Path, error!);
                            else succeeded++;
                            processed++;
                        }
                        catalog.CompleteItems(outcomes);
                    }
                }
                else
                {
                    var results = new ConcurrentBag<(FileSnapshot File, long Item, string? Error)>();
                    // Bound both the whole job and each volume; HDD users can lower the latter to one.
                    var gates = batch.Select(f => System.IO.Path.GetPathRoot(f.File.Path)!)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(root => root, _ => new SemaphoreSlim(options.DeleteWorkersPerVolume), StringComparer.OrdinalIgnoreCase);
                    try
                    {
                        await Parallel.ForEachAsync(batch, new ParallelOptions
                        {
                            MaxDegreeOfParallelism = options.DeleteWorkers,
                            CancellationToken = job.Token
                        }, async (file, token) =>
                        {
                            var gate = gates[System.IO.Path.GetPathRoot(file.File.Path)!];
                            await gate.WaitAsync(token);
                            try
                            {
                                var item = catalog.AddItem(job.Id, file.File.Path, "running");
                                try
                                {
                                    await PermanentDelete(file, token);
                                    results.Add((file, item, null));
                                }
                                catch (Exception ex) when (FileSafety.ExpectedFileError(ex))
                                { results.Add((file, item, ex.Message)); }
                                catch (OperationCanceledException) when (token.IsCancellationRequested)
                                { results.Add((file, item, "Cancelled before deletion.")); }
                            }
                            finally { gate.Release(); }
                        });
                    }
                    finally
                    {
                        // Reconcile finished operations even when cancellation interrupts the batch.
                        var outcomes = new List<ItemOutcome>();
                        foreach (var result in results)
                        {
                            outcomes.Add(new(result.Item, result.Error is null ? "completed" : "failed",
                                result.Error, result.Error is null ? result.File.File.Id : null));
                            if (result.Error is not null) job.Error(result.File.File.Path, result.Error);
                            else succeeded++;
                            processed++;
                        }
                        catalog.CompleteItems(outcomes);
                        foreach (var gate in gates.Values) gate.Dispose();
                    }
                }
                job.Report("deleting", $"{succeeded:N0} files {(plan.Mode == "recycle" ? "removed through Windows Shell" : "permanently deleted")}", processed, plan.Files.Length, true);
            }
            catalog.SetPlanState(plan.Id, "completed");
            finished = true;
        }
        finally
        {
            foreach (var handle in keeperHandles) handle.Dispose();
            catalog.RefreshSingletonGroups();
            if (!finished)
                catalog.SetPlanState(plan.Id, "stopped");
        }
    }

    private static async Task VerifyHash(FileSnapshot file, FileStream stream, CancellationToken token)
    {
        if (file.Hash is null) return;
        var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
        if (hash != file.Hash)
            throw new IOException("Content differs from the scanned duplicate. Rescan before cleanup.");
    }

    private static async Task PermanentDelete(FileSnapshot file, CancellationToken token)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("Windows is required.");
        FileSafety.EnsureNoReparseAncestors(System.IO.Path.GetDirectoryName(file.File.Path)!);
        // Delete by a validated handle, not by a path that could be replaced between checking and deleting.
        using var handle = CreateFile(file.File.Path, 0x80000000 | 0x00010000, 1, IntPtr.Zero, 3, 0x00200000, IntPtr.Zero);
        if (handle.IsInvalid) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        using var stream = new FileStream(handle, FileAccess.Read);
        FileSafety.ValidateSnapshot(file, stream);
        await VerifyHash(file, stream, token);
        token.ThrowIfCancellationRequested();
        var disposition = new FileDisposition { DeleteFile = true };
        if (!SetFileInformationByHandle(handle, 4, ref disposition, (uint)Marshal.SizeOf<FileDisposition>()))
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    public async Task Rename(RenameRequest request, JobContext job)
    {
        long done = 0;
        foreach (var operation in request.Operations)
        {
            job.Token.ThrowIfCancellationRequested();
            var file = catalog.GetFile(operation.FileId);
            var item = catalog.AddItem(job.Id, file.Path, "running");
            try
            {
                FileSafety.ValidateNewName(operation.NewName);
                _ = Snapshot(file);
                var target = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(file.Path)!, operation.NewName);
                if (target.Equals(file.Path, StringComparison.Ordinal))
                    catalog.CompleteItem(item, "completed");
                else
                {
                    File.Move(file.Path, target, overwrite: false);
                    catalog.CompleteItem(item, "completed", renamed: (file.Id, target, operation.NewName));
                }
            }
            catch (Exception ex) when (FileSafety.ExpectedFileError(ex))
            {
                catalog.CompleteItem(item, "failed", ex.Message);
                job.Error(file.Path, ex.Message);
            }
            done++;
            job.Report("renaming", "Renaming files; run a new scan to refresh fuzzy suggestions", done, request.Operations.Length);
            await Task.Yield();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileDisposition { [MarshalAs(UnmanagedType.U1)] public bool DeleteFile; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr security,
        uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle handle, int informationClass,
        ref FileDisposition information, uint size);
}
