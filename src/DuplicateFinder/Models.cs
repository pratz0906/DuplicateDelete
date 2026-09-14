namespace DuplicateFinder;

public sealed record FileRow(long Id, string Name, string Path, string Extension, long Size,
    string ModifiedUtc, string CreatedUtc, string? ExactGroup);

public sealed record FileEntry(string ScanId, string Path, string Name, string Extension,
    long Size, string ModifiedUtc, string CreatedUtc, string NormalizedName);

public sealed record FileSnapshot(FileRow File, string Identity, string? Hash);
public sealed record ScanRequest(string[] Roots, bool Fuzzy = true);
public sealed record DeleteRequest(long[] FileIds, string Mode = "recycle");
public sealed record ConfirmRequest(string Confirmation);
public sealed record RenameOperation(long FileId, string NewName);
public sealed record RenameRequest(RenameOperation[] Operations);
public sealed record Job(string Id, string Kind, string State, string Phase, string Message,
    long Processed, long Total, long Errors, string CreatedUtc, string UpdatedUtc);
public sealed record JobItem(long Id, string Path, string State, string? Error);
public sealed record ItemOutcome(long ItemId, string State, string? Error, long? RemovedFileId);
public sealed record Stats(long Files, long ExactGroups, long FuzzyPairs, long RedundantBytes);
public sealed record AppStatus(Job? Job, Stats Stats);
public sealed record FilePage(IReadOnlyList<FileRow> Files, string? NextCursor, IReadOnlyList<string> Extensions);
public sealed record SimilarMatch(FileRow File, double Score, string Reason);
public sealed record DeletionPlan(string Id, string Mode, int Count, long Bytes,
    IReadOnlyList<FileRow> Files, IReadOnlyList<string> Warnings);
public sealed record StoredPlan(string Id, string Mode, string ScanId, string State,
    FileSnapshot[] Files, FileSnapshot[] Keepers);

public sealed class AppException(string message, int statusCode = 400) : Exception(message)
{
    public int StatusCode { get; } = statusCode;
}

public sealed record FileQuery(string Kind = "all", string Search = "", string Extension = "",
    long MinSize = 0, long? MaxSize = null, string Sort = "name", string Direction = "asc",
    string? After = null, int Limit = 100);

public sealed class AppOptions
{
    public string DataDirectory { get; set; } =
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "DuplicateFinder");
    public int HashWorkers { get; set; } = 2;
    public int DeleteWorkers { get; set; } = 2;
    public int DeleteWorkersPerVolume { get; set; } = 2;
    public int FuzzyCandidateLimit { get; set; } = 100;
}
