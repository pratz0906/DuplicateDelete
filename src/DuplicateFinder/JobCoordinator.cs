using System.Threading.Channels;

namespace DuplicateFinder;

public sealed class JobCoordinator : BackgroundService
{
    private sealed record Work(Job Job, Func<JobContext, Task> Run, CancellationTokenSource Cancellation);
    private readonly Channel<Work> queue = Channel.CreateBounded<Work>(1);
    private readonly Catalog catalog;
    private readonly ILogger<JobCoordinator> logger;
    private readonly object gate = new();
    private Work? active;
    private Job? latest;
    public bool RequiresRescan { get; private set; }

    public JobCoordinator(Catalog catalog, ILogger<JobCoordinator> logger)
    {
        this.catalog = catalog;
        this.logger = logger;
        catalog.RecoverInterruptedJobs();
        latest = catalog.Jobs().FirstOrDefault();
        RequiresRescan = catalog.RequiresRescan || catalog.Jobs().TakeWhile(j => j.Kind != "scan" || j.State != "completed")
            .Any(j => j.State == "interrupted" && j.Kind is "delete" or "rename");
        if (RequiresRescan) catalog.SetRequiresRescan(true);
    }

    public Job? Latest => Volatile.Read(ref latest);

    public T WhenIdle<T>(Func<T> action)
    {
        lock (gate)
        {
            if (active is not null) throw new AppException("Another scan or file operation is active. Wait or cancel it first.", 409);
            return action();
        }
    }

    public Job Start(string kind, Func<JobContext, Task> run)
    {
        lock (gate)
        {
            if (active is not null) throw new AppException("Another job is already active.", 409);
            if (kind != "scan" && RequiresRescan)
                throw new AppException("An earlier operation was interrupted. Complete a fresh scan before cleanup.", 409);
            var now = DateTime.UtcNow.ToString("O");
            var job = new Job(Guid.NewGuid().ToString("N"), kind, "queued", "queued",
                "Waiting for worker", 0, 0, 0, now, now);
            var work = new Work(job, run, new CancellationTokenSource());
            catalog.SaveJob(job);
            if (kind != "scan")
            {
                catalog.SetRequiresRescan(true);
                RequiresRescan = true;
            }
            active = work;
            latest = job;
            if (!queue.Writer.TryWrite(work))
            {
                active = null;
                work.Cancellation.Dispose();
                latest = job with { State = "failed", Message = "Worker queue unavailable." };
                catalog.SaveJob(latest);
                throw new AppException("Worker queue unavailable.", 503);
            }
            return job;
        }
    }

    public Job Cancel(string id)
    {
        lock (gate)
        {
            if (active is null || active.Job.Id != id)
                throw new AppException("Job is not active.", 409);
            active.Cancellation.Cancel();
            return latest!;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await foreach (var work in queue.Reader.ReadAllAsync(stoppingToken))
            {
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, work.Cancellation.Token);
                var context = new JobContext(work.Job, linked.Token, catalog, Update);
                try
                {
                    context.Report("starting", "Starting job", force: true);
                    await work.Run(context);
                    // Workers decide their safe cancellation boundary; a finished publish/delete is not undone.
                    context.Finish("completed");
                    if (work.Job.Kind == "scan" || context.Errors == 0)
                    {
                        catalog.SetRequiresRescan(false);
                        RequiresRescan = false;
                    }
                }
                catch (OperationCanceledException) when (linked.IsCancellationRequested)
                {
                    if (work.Job.Kind != "scan") RequiresRescan = true;
                    context.Finish(stoppingToken.IsCancellationRequested ? "interrupted" : "cancelled",
                        "Stopped at a safe boundary. Completed file operations were not rolled back.");
                }
                catch (Exception ex)
                {
                    // Top-level job boundary: persist failure and log details instead of losing the worker.
                    logger.LogError(ex, "Job {JobId} failed", work.Job.Id);
                    if (work.Job.Kind != "scan") RequiresRescan = true;
                    context.Finish("failed", ex.Message);
                }
                finally
                {
                    catalog.MarkUnfinishedItems(work.Job.Id);
                    lock (gate) active = null;
                    work.Cancellation.Dispose();
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private void Update(Job job)
    {
        lock (gate) latest = job;
        catalog.SaveJob(job);
    }
}

public sealed class JobContext(Job job, CancellationToken token, Catalog catalog, Action<Job> update)
{
    private Job current = job;
    private long lastReport;
    public string Id => current.Id;
    public CancellationToken Token => token;
    public long Errors { get; private set; }
    public void Error(string path, string message)
    {
        Errors++;
        // Keep exceptional scans bounded while retaining the complete error count.
        if (Errors <= 1000) catalog.AddItem(Id, path, "failed", message);
    }

    public void Report(string phase, string message, long processed = 0, long total = 0, bool force = false)
    {
        current = current with { Phase = phase, Message = message, Processed = processed, Total = total,
            Errors = Errors, State = "running", UpdatedUtc = DateTime.UtcNow.ToString("O") };
        if (force || Environment.TickCount64 - lastReport >= 500)
        {
            lastReport = Environment.TickCount64;
            update(current);
        }
    }

    public void Finish(string state, string? message = null)
    {
        current = current with { State = state, Errors = Errors,
            Message = message ?? (Errors == 0 ? "Completed" : $"Completed with {Errors:N0} warnings/errors; inspect job details."),
            UpdatedUtc = DateTime.UtcNow.ToString("O") };
        update(current);
    }
}
