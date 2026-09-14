using System.Diagnostics;
using DuplicateFinder;
using Microsoft.AspNetCore.Http;
using Microsoft.Data.Sqlite;

namespace DuplicateFinder.Tests;

public sealed class EngineTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "DuplicateFinderTests", Guid.NewGuid().ToString("N"));
    private readonly AppOptions options;
    private readonly Catalog catalog;
    private readonly List<Job> updates = [];

    public EngineTests()
    {
        Directory.CreateDirectory(root);
        options = new() { DataDirectory = Path.Combine(root, "data"), FuzzyCandidateLimit = 20 };
        catalog = new(options);
    }

    private string Folder(string name = "files") => Directory.CreateDirectory(Path.Combine(root, name)).FullName;
    private string Write(string name, string content, string folder = "files")
    {
        var path = Path.Combine(Folder(folder), name);
        File.WriteAllText(path, content);
        return path;
    }

    private JobContext Context(string kind = "scan", CancellationToken token = default)
    {
        var now = DateTime.UtcNow.ToString("O");
        return new(new(Guid.NewGuid().ToString("N"), kind, "queued", "", "", 0, 0, 0, now, now),
            token, catalog, updates.Add);
    }

    private async Task Scan(bool fuzzy = true, string folder = "files")
    {
        var context = Context();
        await new ScanEngine(catalog, options).Run(new([Folder(folder)], fuzzy), context);
    }

    [Fact]
    public void RootsRequireExplicitSelectionAndCollapseOverlaps()
    {
        var parent = Folder();
        var child = Directory.CreateDirectory(Path.Combine(parent, "nested")).FullName;
        Assert.Throws<AppException>(() => FileSafety.NormalizeRoots([]));
        Assert.Equal([parent], FileSafety.NormalizeRoots([child, parent, parent + "\\"]));
    }

    [Fact]
    public void DriveRootContainsNestedFoldersWithoutMatchingSiblings()
    {
        Assert.True(FileSafety.IsWithin(@"C:\Example\Nested", @"C:\"));
        Assert.True(FileSafety.IsWithin(@"C:\Example\Nested", @"C:\Example\"));
        Assert.False(FileSafety.IsWithin(@"C:\Examples", @"C:\Example"));
        Assert.Equal([Path.GetPathRoot(root)!], FileSafety.NormalizeRoots([root, Path.GetPathRoot(root)!]));
    }

    [Fact]
    public void RescanRequirementSurvivesCatalogRestart()
    {
        catalog.SetRequiresRescan(true);
        Assert.True(new Catalog(options).RequiresRescan);
        catalog.SetRequiresRescan(false);
        Assert.False(new Catalog(options).RequiresRescan);
    }

    [Theory]
    [InlineData("Quarterly Report (1).pdf", "quarterly report")]
    [InlineData("Quarterly_Report - Copy.pdf", "quarterly report")]
    [InlineData("Budget2024.xlsx", "budget2024")]
    public void NamesNormalizeWithoutErasingMeaningfulNumbers(string name, string expected) =>
        Assert.Equal(expected, Similarity.Normalize(name));

    [Fact]
    public void FuzzyScoreUsesBothNamesAndSize()
    {
        Assert.Equal(100, Similarity.Score("quarterly report", "quarterly report", 100, 100));
        Assert.True(Similarity.Score("quarterly report", "quarterly reports", 100, 98) >= 85);
        Assert.Equal(0, Similarity.Score("quarterly report", "quarterly report", 100, 50));
        Assert.True(Similarity.Score("invoice alpha", "holiday photo", 100, 100) < 85);
    }

    [Theory]
    [InlineData("CON.txt")]
    [InlineData("..")]
    [InlineData("bad\\name.txt")]
    [InlineData("bad:name.txt")]
    [InlineData("name.")]
    public void RenameRejectsInvalidNames(string name) =>
        Assert.Throws<AppException>(() => FileSafety.ValidateNewName(name));

    [Fact]
    public async Task ExactMatchingUsesContentsAcrossNamesAndIncludesEmptyFiles()
    {
        Write("one.txt", "identical");
        Write("different-name.bin", "identical");
        Write("same-size.txt", "different");
        Write("empty1.txt", "");
        Write("empty2.txt", "");
        await Scan(false);
        var stats = catalog.GetStats();
        Assert.Equal(5, stats.Files);
        Assert.Equal(2, stats.ExactGroups);
        Assert.Equal(9, stats.RedundantBytes);
        Assert.Equal(4, catalog.Query(new(Kind: "exact")).Files.Count);
        Assert.Null(catalog.Query(new(Search: "same-size")).Files.Single().ExactGroup);
    }

    [Fact]
    public async Task FuzzyMatchesAreSeparateAndExplainTheirHeuristic()
    {
        Write("Annual Report.txt", "aaaaaaaaaa");
        Write("Annual Report - Copy.txt", "bbbbbbbbbb");
        Write("Unrelated.txt", "cccccccccc");
        await Scan();
        Assert.Equal(0, catalog.GetStats().ExactGroups);
        Assert.Equal(1, catalog.GetStats().FuzzyPairs);
        var files = catalog.Query(new(Kind: "fuzzy")).Files;
        Assert.Equal(2, files.Count);
        var match = Assert.Single(catalog.Similar(files[0].Id));
        Assert.Contains("not proof", match.Reason);
        Assert.Equal(100, match.Score);
    }

    [Fact]
    public async Task CursorPagingIsStableWithDuplicateSortValuesAndFilters()
    {
        Write("same.txt", "same", "a");
        Write("same.txt", "same", "b");
        Write("same.txt", "same", "c");
        await new ScanEngine(catalog, options).Run(new([Folder("a"), Folder("b"), Folder("c")], false), Context());
        var query = new FileQuery(Kind: "exact", Search: "same", Extension: ".txt", Sort: "size", Limit: 1);
        var ids = new HashSet<long>();
        var page = catalog.Query(query);
        while (true)
        {
            Assert.True(ids.Add(Assert.Single(page.Files).Id));
            if (page.NextCursor is null) break;
            page = catalog.Query(query with { After = page.NextCursor });
        }
        Assert.Equal(3, ids.Count);
        Assert.Empty(catalog.Query(new(Kind: "exact", Extension: ".pdf")).Files);
        Assert.Empty(catalog.Query(new(Kind: "exact", MinSize: 10)).Files);
    }

    [Fact]
    public async Task CancelledScanDoesNotReplacePublishedResults()
    {
        Write("original.txt", "original");
        await Scan(false);
        var active = catalog.ActiveScan;
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            new ScanEngine(catalog, options).Run(new([Folder()], false), Context(token: cancellation.Token)));
        Assert.Equal(active, catalog.ActiveScan);
        Assert.Equal(1, catalog.GetStats().Files);
    }

    [Fact]
    public async Task CleanupCannotRemoveEveryExactCopy()
    {
        Write("one.txt", "same");
        Write("two.txt", "same");
        await Scan(false);
        var engine = new CleanupEngine(catalog, new FakeRecycle(), options);
        var ids = catalog.Query(new()).Files.Select(f => f.Id).ToArray();
        Assert.Throws<AppException>(() => engine.CreatePlan(new(ids)));
    }

    [Fact]
    public async Task PermanentDeleteRequiresConfirmationAndUpdatesCatalog()
    {
        var keeper = Write("one.txt", "same");
        Write("two.txt", "same");
        await Scan(false);
        var engine = new CleanupEngine(catalog, new FakeRecycle(), options);
        var file = catalog.Query(new(Search: "two")).Files.Single();
        var plan = engine.CreatePlan(new([file.Id], "permanent"));
        Assert.Throws<AppException>(() => engine.ValidatePlan(plan.Id, "RECYCLE"));
        var stored = engine.ValidatePlan(plan.Id, "DELETE PERMANENTLY");
        catalog.SetPlanState(plan.Id, "executing");
        await engine.Delete(stored, Context("delete"));
        Assert.False(File.Exists(file.Path));
        Assert.True(File.Exists(keeper));
        Assert.Equal(1, catalog.GetStats().Files);
        Assert.Equal(0, catalog.GetStats().ExactGroups);
        Assert.Throws<AppException>(() => engine.ValidatePlan(plan.Id, "DELETE PERMANENTLY"));
    }

    [Fact]
    public async Task ChangedSelectedFileIsNotDeleted()
    {
        Write("one.txt", "same");
        var selectedPath = Write("two.txt", "same");
        await Scan(false);
        var engine = new CleanupEngine(catalog, new FakeRecycle(), options);
        var file = catalog.Query(new(Search: "two")).Files.Single();
        var plan = engine.CreatePlan(new([file.Id], "permanent"));
        var stored = engine.ValidatePlan(plan.Id, "DELETE PERMANENTLY");
        File.WriteAllText(selectedPath, "changed");
        catalog.SetPlanState(plan.Id, "executing");
        await engine.Delete(stored, Context("delete"));
        Assert.True(File.Exists(selectedPath));
        Assert.Equal(2, catalog.GetStats().Files);
    }

    [Fact]
    public async Task ChangedKeeperPreventsCleanup()
    {
        var keeper = Write("one.txt", "same");
        var selected = Write("two.txt", "same");
        await Scan(false);
        var engine = new CleanupEngine(catalog, new FakeRecycle(), options);
        var plan = engine.CreatePlan(new([catalog.Query(new(Search: "two")).Files.Single().Id], "permanent"));
        File.WriteAllText(keeper, "lost");
        catalog.SetPlanState(plan.Id, "executing");
        await Assert.ThrowsAsync<IOException>(() => engine.Delete(catalog.LoadPlan(plan.Id), Context("delete")));
        Assert.True(File.Exists(selected));
    }

    [Fact]
    public async Task RecycleFailureNeverFallsBackToPermanentDelete()
    {
        var path = Write("unique.txt", "unique");
        await Scan(false);
        var fake = new FakeRecycle();
        var engine = new CleanupEngine(catalog, fake, options);
        var plan = engine.CreatePlan(new([catalog.Query(new()).Files.Single().Id]));
        catalog.SetPlanState(plan.Id, "executing");
        await engine.Delete(catalog.LoadPlan(plan.Id), Context("delete"));
        Assert.Equal(1, fake.Calls);
        Assert.True(File.Exists(path));
        Assert.Equal(1, catalog.GetStats().Files);
    }

    [Fact]
    public async Task RenamePersistsAndInvalidatesOldSearchAndCursor()
    {
        Write("alpha.txt", "a");
        Write("beta.txt", "b");
        await Scan(false);
        var first = catalog.Query(new(Limit: 1));
        var file = first.Files.Single();
        await new CleanupEngine(catalog, new FakeRecycle(), options)
            .Rename(new([new(file.Id, "renamed.txt")]), Context("rename"));
        Assert.Equal("renamed.txt", catalog.GetFile(file.Id).Name);
        Assert.Single(catalog.Query(new(Search: "renamed")).Files);
        Assert.Empty(catalog.Query(new(Search: "alpha")).Files);
        Assert.Throws<AppException>(() => catalog.Query(new(Limit: 1, After: first.NextCursor)));
    }

    [Fact]
    public async Task CsvExportUsesFiltersAndEscapesSpreadsheetFormulas()
    {
        Write("=danger.txt", "a");
        Write("normal.pdf", "b");
        await Scan(false);
        using var writer = new StringWriter();
        await catalog.Export(new(Extension: ".txt"), writer, CancellationToken.None);
        var text = writer.ToString();
        Assert.Contains("'=danger.txt", text);
        Assert.DoesNotContain("normal.pdf", text);
    }

    [Fact]
    public async Task ExplicitZeroMaximumFiltersEmptyFilesInsteadOfDisablingBound()
    {
        Write("empty.txt", "");
        Write("content.txt", "not empty");
        await Scan(false);
        Assert.Equal("empty.txt", Assert.Single(catalog.Query(new(MaxSize: 0)).Files).Name);
        Assert.Equal(2, catalog.Query(new()).Files.Count);
        Assert.Throws<AppException>(() => catalog.Query(new(MinSize: 1, MaxSize: 0)));
        using var writer = new StringWriter();
        await catalog.Export(new(MaxSize: 0), writer, CancellationToken.None);
        Assert.Contains("empty.txt", writer.ToString());
        Assert.DoesNotContain("content.txt", writer.ToString());
    }

    [Fact]
    public async Task PermanentDeletionProcessesMultipleIndependentFiles()
    {
        for (var i = 0; i < 12; i++) Write($"unique-{i}.txt", $"different-content-{i}");
        await Scan(false);
        var engine = new CleanupEngine(catalog, new FakeRecycle(), options);
        var files = catalog.Query(new()).Files;
        var plan = engine.CreatePlan(new(files.Select(f => f.Id).ToArray(), "permanent"));
        catalog.SetPlanState(plan.Id, "executing");
        await engine.Delete(catalog.LoadPlan(plan.Id), Context("delete"));
        Assert.All(files, file => Assert.False(File.Exists(file.Path)));
        Assert.Equal(0, catalog.GetStats().Files);
    }

    [Fact]
    public void LocalAccessRejectsRemoteOriginsAndWrongTokens()
    {
        var access = new LocalAccess(5080, false);
        Assert.True(access.AllowedHost(new HostString("127.0.0.1", 5080)));
        Assert.False(access.AllowedHost(new HostString("attacker.example", 5080)));
        Assert.True(access.AllowedOrigin("http://127.0.0.1:5080"));
        Assert.False(access.AllowedOrigin("http://attacker.example:5080"));
        Assert.False(access.AllowedOrigin("http://127.0.0.1:5173"));
        Assert.True(access.HasToken(access.Token));
        Assert.False(access.HasToken(""));
    }

    [Fact]
    public void RestartMarksActiveJobsInterrupted()
    {
        var now = DateTime.UtcNow.ToString("O");
        catalog.SaveJob(new("job", "delete", "running", "", "", 0, 0, 0, now, now));
        catalog.RecoverInterruptedJobs();
        Assert.Equal("interrupted", catalog.Jobs().Single().State);
    }

    [Fact]
    public async Task FreshScanClearsPersistentMutationLock()
    {
        Write("fixture.txt", "fresh scan");
        catalog.SetRequiresRescan(true);
        using var coordinator = new JobCoordinator(catalog,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<JobCoordinator>.Instance);
        Assert.Throws<AppException>(() => coordinator.Start("rename", _ => Task.CompletedTask));
        await coordinator.StartAsync(CancellationToken.None);
        try
        {
            coordinator.Start("scan", context => new ScanEngine(catalog, options).Run(new([Folder()], false), context));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (coordinator.Latest?.State is "queued" or "running")
                await Task.Delay(10, timeout.Token);
        }
        finally { await coordinator.StopAsync(CancellationToken.None); }
        Assert.Equal("completed", coordinator.Latest?.State);
        Assert.False(coordinator.RequiresRescan);
        Assert.False(new Catalog(options).RequiresRescan);
    }

    [OptInFact("DUPLICATE_FINDER_NATIVE_RECYCLE")]
    [Trait("Category", "NativeRecycle")]
    public async Task NativeRecycleRemovesOnlyItsDisposableFixture()
    {
        var paths = Enumerable.Range(0, 4).Select(_ =>
            Write($"DuplicateFinder-native-smoke-{Guid.NewGuid():N}.txt", "Disposable native recycle verification.")).ToArray();
        var retained = Write("retained.txt", "Do not recycle this test fixture.");
        var adapter = new NativeRecycleBin();
        var outcomes = await adapter.RecycleAsync(paths, CancellationToken.None);
        Assert.Equal(paths.Length, outcomes.Count);
        Assert.All(outcomes, result =>
        {
            Assert.True(result.Success, result.Error);
            Assert.True(result.Recycled, "Windows did not report a new Recycle Bin item.");
            Assert.False(File.Exists(result.Path));
        });
        var cancelled = await adapter.RecycleAsync([retained], new CancellationToken(true));
        Assert.False(Assert.Single(cancelled).Success);
        Assert.True(File.Exists(retained));
    }

    [OptInFact("DUPLICATE_FINDER_BENCHMARK")]
    [Trait("Category", "Performance")]
    public void IndexedCatalogSupportsMillionRowWindowWithoutMaterializingAllFiles()
    {
        var watch = Stopwatch.StartNew();
        for (var batch = 0; batch < 1000; batch++)
        {
            var entries = Enumerable.Range(batch * 1000, 1000).Select(i =>
                new FileEntry("benchmark", $@"C:\Synthetic\file-{i:D7}.txt", $"file-{i:D7}.txt", ".txt",
                    i, "2026-01-01T00:00:00.0000000Z", "2026-01-01T00:00:00.0000000Z", $"file {i:D7}")).ToArray();
            catalog.InsertFiles(entries);
        }
        catalog.PublishScan("benchmark");
        var ingest = watch.Elapsed;
        Assert.Equal(1_000_000, catalog.GetStats().Files);
        catalog.Query(new());
        watch.Restart();
        for (var i = 0; i < 20; i++)
            Assert.Equal(100, catalog.Query(new(Sort: i % 2 == 0 ? "name" : "size")).Files.Count);
        var queryTime = watch.Elapsed;
        Assert.True(queryTime < TimeSpan.FromSeconds(10), $"20 indexed windows took {queryTime}.");
        Console.WriteLine($"BENCHMARK: 1,000,000 metadata inserts {ingest}; 20 warm 100-row windows {queryTime}; managed memory {GC.GetTotalMemory(false):N0} bytes");
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        Directory.Delete(root, recursive: true);
    }

    private sealed class FakeRecycle : IRecycleBin
    {
        public int Calls { get; private set; }
        public Task<IReadOnlyList<RecycleResult>> RecycleAsync(IReadOnlyList<string> paths, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult<IReadOnlyList<RecycleResult>>(paths.Select(p => new RecycleResult(p, false, "Recycling unavailable in fake adapter")).ToArray());
        }
    }

    public sealed class OptInFactAttribute : FactAttribute
    {
        public OptInFactAttribute(string variable)
        {
            if (Environment.GetEnvironmentVariable(variable) != "1")
                Skip = $"Set {variable}=1 to run this opt-in test.";
        }
    }
}
