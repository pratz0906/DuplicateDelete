using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace DuplicateFinder;

public sealed class ScanEngine(Catalog catalog, AppOptions options)
{
    public async Task Run(ScanRequest request, JobContext job)
    {
        var roots = FileSafety.NormalizeRoots(request.Roots);
        foreach (var root in roots)
            if (FileSafety.IsExcludedDirectory(root, options.DataDirectory))
                throw new AppException($"Folder is excluded for safety: {root}");
        long count = 0;
        var pending = new Stack<string>(roots.Reverse());
        var batch = new List<FileEntry>(256);
        job.Report("enumerating", "Enumerating selected folders", force: true);
        while (pending.TryPop(out var directory))
        {
            job.Token.ThrowIfCancellationRequested();
            try
            {
                foreach (var entry in new DirectoryInfo(directory).EnumerateFileSystemInfos("*",
                    new EnumerationOptions { RecurseSubdirectories = false, IgnoreInaccessible = false, AttributesToSkip = 0 }))
                {
                    job.Token.ThrowIfCancellationRequested();
                    try
                    {
                        var attributes = entry.Attributes;
                        if ((attributes & FileAttributes.ReparsePoint) != 0 || FileSafety.IsPlaceholder(attributes))
                        {
                            job.Error(entry.FullName, "Skipped linked or cloud-placeholder entry; no downloads are triggered.");
                            continue;
                        }
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            if (!FileSafety.IsExcludedDirectory(entry.FullName, options.DataDirectory))
                                pending.Push(entry.FullName);
                            continue;
                        }
                        if (entry is not FileInfo file) continue;
                        batch.Add(new(job.Id, file.FullName, file.Name, file.Extension.ToLowerInvariant(),
                            file.Length, file.LastWriteTimeUtc.ToString("O"), file.CreationTimeUtc.ToString("O"),
                            Similarity.Normalize(file.Name)));
                        count++;
                        if (batch.Count == 256) { catalog.InsertFiles(batch); batch.Clear(); }
                        job.Report("enumerating", $"Scanning {directory}", count);
                    }
                    catch (Exception ex) when (FileSafety.ExpectedFileError(ex))
                    { job.Error(entry.FullName, ex.Message); }
                }
            }
            catch (Exception ex) when (FileSafety.ExpectedFileError(ex))
            { job.Error(directory, ex.Message); }
        }
        if (batch.Count > 0) catalog.InsertFiles(batch);
        if (count == 0 && job.Errors > 0)
            throw new IOException("No files could be cataloged. Previous results were retained; inspect scan errors.");

        job.Report("hashing", "Hashing equal-size candidates (including empty files)", 0, count, true);
        long after = 0, hashed = 0;
        while (true)
        {
            job.Token.ThrowIfCancellationRequested();
            var page = catalog.ScanPage(job.Id, after, true);
            if (page.Count == 0) break;
            var results = new ConcurrentBag<(long Id, string Hash, string Identity)>();
            var errors = new ConcurrentBag<(string Path, string Message)>();
            await Parallel.ForEachAsync(page, new ParallelOptions
            {
                MaxDegreeOfParallelism = options.HashWorkers,
                CancellationToken = job.Token
            }, async (file, token) =>
            {
                try
                {
                    await using var stream = FileSafety.OpenStableRead(file.Path);
                    var identity = FileSafety.Identity(stream.SafeFileHandle);
                    FileSafety.ValidateSnapshot(new(file, identity, null), stream);
                    var hash = Convert.ToHexString(await SHA256.HashDataAsync(stream, token));
                    FileSafety.ValidateSnapshot(new(file, identity, null), stream);
                    results.Add((file.Id, hash, identity));
                }
                catch (Exception ex) when (FileSafety.ExpectedFileError(ex))
                { errors.Add((file.Path, ex.Message)); }
            });
            foreach (var error in errors) job.Error(error.Path, error.Message);
            catalog.SaveHashes(results);
            hashed += page.Count;
            after = page[^1].Id;
            job.Report("hashing", $"Hashed {hashed:N0} equal-size candidates", hashed, count);
        }
        job.Token.ThrowIfCancellationRequested();
        catalog.AssignExactGroups(job.Id);

        if (request.Fuzzy)
        {
            after = 0;
            long scored = 0, truncated = 0;
            var pairs = new List<(long Left, long Right, double Score, string Reason)>();
            while (true)
            {
                job.Token.ThrowIfCancellationRequested();
                var page = catalog.ScanPage(job.Id, after, false);
                if (page.Count == 0) break;
                foreach (var file in page)
                {
                    job.Token.ThrowIfCancellationRequested();
                    var candidates = catalog.FuzzyCandidates(job.Id, file, options.FuzzyCandidateLimit);
                    if (candidates.Truncated) truncated++;
                    var normalized = Similarity.Normalize(file.Name);
                    var best = new List<(long Left, long Right, double Score, string Reason)>();
                    foreach (var candidate in candidates.Files)
                    {
                        if (file.ExactGroup is not null && file.ExactGroup == candidate.ExactGroup) continue;
                        var score = Similarity.Score(normalized, Similarity.Normalize(candidate.Name), file.Size, candidate.Size);
                        if (score >= 85)
                        {
                            best.Add((file.Id, candidate.Id, score,
                                "Similar normalized filename; same extension; size within 10%. Heuristic, not proof of identical content."));
                        }
                    }
                    pairs.AddRange(best.OrderByDescending(p => p.Score).ThenBy(p => p.Right).Take(10));
                    if (pairs.Count >= 256) { catalog.SaveSimilar(pairs); pairs.Clear(); }
                    scored++;
                    job.Report("fuzzy", $"Comparing indexed filename candidates ({truncated:N0} capped searches)", scored, count);
                }
                after = page[^1].Id;
            }
            if (pairs.Count > 0) catalog.SaveSimilar(pairs);
            if (truncated > 0)
                job.Error("", $"{truncated:N0} candidate searches exceeded the configured cap; fuzzy results are not exhaustive. Narrow roots or increase FuzzyCandidateLimit.");
        }
        job.Token.ThrowIfCancellationRequested();
        job.Report("publishing", "Publishing completed catalog", count, count, true);
        catalog.PublishScan(job.Id);
        // Publishing is the commit point. Cancellation afterwards only skips maintenance.
        catalog.PruneInactiveScans(job.Token);
        job.Report("complete", "Catalog ready", count, count, true);
    }
}
