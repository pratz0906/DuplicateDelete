using System.Net;
using System.Text;
using System.Text.Json;
using DuplicateFinder;

var builder = WebApplication.CreateBuilder(args);
var options = builder.Configuration.GetSection("App").Get<AppOptions>() ?? new();
options.DataDirectory = Path.GetFullPath(options.DataDirectory);
if (options.HashWorkers is < 1 or > 8 || options.DeleteWorkers is < 1 or > 8 ||
    options.DeleteWorkersPerVolume is < 1 or > 8 ||
    options.FuzzyCandidateLimit is < 1 or > 500)
    throw new InvalidOperationException("Worker counts must be 1-8 and FuzzyCandidateLimit 1-500.");
var port = builder.Configuration.GetValue("Port", 5080);
if (port is < 1024 or > 65535) throw new InvalidOperationException("Port must be between 1024 and 65535.");
builder.WebHost.ConfigureKestrel(server =>
{
    server.Listen(IPAddress.Loopback, port);
    server.Limits.MaxRequestBodySize = 1024 * 1024;
});
Directory.CreateDirectory(options.DataDirectory);
using var instanceLock = new FileStream(Path.Combine(options.DataDirectory, "instance.lock"),
    FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<Catalog>();
builder.Services.AddSingleton<JobCoordinator>();
builder.Services.AddHostedService(provider => provider.GetRequiredService<JobCoordinator>());
builder.Services.AddSingleton<ScanEngine>();
builder.Services.AddSingleton<IRecycleBin, NativeRecycleBin>();
builder.Services.AddSingleton<CleanupEngine>();
var app = builder.Build();
var access = new LocalAccess(port, app.Environment.IsDevelopment());
var catalog = app.Services.GetRequiredService<Catalog>();
var jobs = app.Services.GetRequiredService<JobCoordinator>();

app.Use(async (context, next) =>
{
    try { await next(context); }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
    catch (Exception ex) when (!context.Response.HasStarted)
    {
        var status = ex switch
        {
            AppException error => error.StatusCode,
            BadHttpRequestException => 400,
            JsonException or FormatException or ArgumentException => 400,
            IOException or UnauthorizedAccessException => 409,
            _ => 500
        };
        app.Logger.Log(status >= 500 ? LogLevel.Error : LogLevel.Warning, ex, "Request failed");
        context.Response.StatusCode = status;
        await context.Response.WriteAsJsonAsync(new { error = status == 500 ? "Unexpected server failure. See local server logs." : ex.Message });
    }
});
app.Use(access.Invoke);
app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/session", () => new { token = access.Token });
app.MapGet("/api/status", () => new AppStatus(jobs.Latest, catalog.GetStats()));
app.MapGet("/api/jobs", catalog.Jobs);
app.MapGet("/api/jobs/{id}/items", (string id, long? after, int? limit) => catalog.Items(id, after ?? 0, limit ?? 100));
app.MapPost("/api/jobs/{id}/cancel", (string id) => jobs.Cancel(id));
app.MapGet("/api/drives", () => new
{
    drives = DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable)
        .Select(d => new { name = d.Name, path = d.RootDirectory.FullName, freeBytes = d.AvailableFreeSpace, totalBytes = d.TotalSize })
});
app.MapGet("/api/browse", (string path) =>
{
    var full = FileSafety.NormalizeDirectory(path);
    var folders = new DirectoryInfo(full).EnumerateDirectories("*", new EnumerationOptions
    {
        IgnoreInaccessible = false, AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.System
    }).Where(d => !FileSafety.IsExcludedDirectory(d.FullName, options.DataDirectory))
      .Take(1001).Select(d => new { name = d.Name, path = d.FullName }).ToArray();
    if (folders.Length > 1000)
        throw new AppException("More than 1,000 subfolders. Paste the required folder path instead.", 413);
    return new { path = full, parent = Directory.GetParent(full)?.FullName, folders };
});
app.MapPost("/api/scans", (ScanRequest request, ScanEngine engine) =>
{
    if (request.Roots is null) throw new AppException("Select at least one folder.");
    var normalized = FileSafety.NormalizeRoots(request.Roots);
    return jobs.Start("scan", job => engine.Run(request with { Roots = normalized }, job));
});
app.MapGet("/api/files", (HttpRequest request) => catalog.Query(ParseQuery(request)));
app.MapGet("/api/groups/{id:long}", (long id) => new { files = catalog.Group(id) });
app.MapGet("/api/similar/{id:long}", (long id) => new { matches = catalog.Similar(id) });
app.MapPost("/api/deletion-plans", (DeleteRequest request, CleanupEngine engine) =>
    jobs.WhenIdle(() => engine.CreatePlan(request)));
app.MapPost("/api/deletion-plans/{id}/execute", (string id, ConfirmRequest request, CleanupEngine engine) =>
    jobs.WhenIdle(() =>
    {
        var plan = engine.ValidatePlan(id, request.Confirmation);
        var job = jobs.Start("delete", context => engine.Delete(plan, context));
        catalog.SetPlanState(id, "executing");
        return job;
    }));
app.MapPost("/api/rename", (RenameRequest request, CleanupEngine engine) =>
{
    if (request.Operations is null || request.Operations.Length is 0 or > 5000 ||
        request.Operations.Select(o => o.FileId).Distinct().Count() != request.Operations.Length)
        throw new AppException("Supply between 1 and 5,000 distinct file rename operations.");
    foreach (var operation in request.Operations) FileSafety.ValidateNewName(operation.NewName);
    return jobs.Start("rename", job => engine.Rename(request, job));
});
app.MapGet("/api/export", async (HttpContext context) =>
{
    var query = ParseQuery(context.Request) with { Limit = 500, After = null };
    Catalog.ValidateQuery(query);
    context.Response.ContentType = "text/csv; charset=utf-8";
    context.Response.Headers.ContentDisposition = "attachment; filename=duplicate-finder.csv";
    await using var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(true), leaveOpen: true);
    await catalog.Export(query, writer, context.RequestAborted);
});
app.MapGet("/api/events", async (HttpContext context) =>
{
    context.Response.ContentType = "text/event-stream";
    var jsonOptions = new JsonSerializerOptions(JsonSerializerDefaults.Web);
    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
    do
    {
        var status = JsonSerializer.Serialize(new AppStatus(jobs.Latest, catalog.GetStats()), jsonOptions);
        await context.Response.WriteAsync($"data: {status}\n\n", context.RequestAborted);
        await context.Response.Body.FlushAsync(context.RequestAborted);
    } while (await timer.WaitForNextTickAsync(context.RequestAborted));
});
app.MapFallback(async context =>
{
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.StatusCode = 404;
        await context.Response.WriteAsJsonAsync(new { error = "Endpoint not found." });
    }
    else
    {
        var index = Path.Combine(app.Environment.WebRootPath ?? Path.Combine(app.Environment.ContentRootPath, "wwwroot"), "index.html");
        if (File.Exists(index))
        {
            context.Response.ContentType = "text/html";
            await context.Response.SendFileAsync(index);
        }
        else
        {
            context.Response.StatusCode = 503;
            await context.Response.WriteAsync("Frontend is not built. Run .\\build.ps1 and restart the application.");
        }
    }
});
app.Run();

static FileQuery ParseQuery(HttpRequest request)
{
    string Get(string key, string fallback = "") => request.Query[key].FirstOrDefault() ?? fallback;
    long? Size(string key) => string.IsNullOrEmpty(Get(key)) ? null : long.Parse(Get(key), System.Globalization.CultureInfo.InvariantCulture);
    return new(Get("kind", "all"), Get("search").Trim(), Get("extension"), Size("minSize") ?? 0, Size("maxSize"),
        Get("sort", "name"), Get("direction", "asc"), request.Query["after"].FirstOrDefault(),
        int.Parse(Get("limit", "100"), System.Globalization.CultureInfo.InvariantCulture));
}

public partial class Program;
