using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace ThreeCommerce.BuildingBlocks.Infrastructure.Scheduling;

/// <summary>Persists job runs (mt6_3). One per service, over its own DbContext.</summary>
public interface IJobRunStore
{
    public void Add(JobRun run);

    public Task SaveAsync(CancellationToken ct);

    public Task<List<JobRun>> RecentAsync(string? jobName, int take, CancellationToken ct);

    /// <summary>
    /// Cross-process single-flight for one job (audit C4, ADR-0090): <c>[DisallowConcurrentExecution]</c> only holds inside one
    /// process, but a rolling deploy runs the old and the new pod side by side, and a scaled-out service runs several. Returns a
    /// handle that holds the job's lock until disposed, or <c>null</c> when another process is already running it. The default
    /// is "always acquired" (stores without a shared database, unit tests).
    /// </summary>
    public ValueTask<IAsyncDisposable?> TryAcquireRunLockAsync(string jobName, CancellationToken ct) =>
        ValueTask.FromResult<IAsyncDisposable?>(NoLock.Instance);
}

/// <summary>The "no shared lock needed" handle.</summary>
internal sealed class NoLock : IAsyncDisposable
{
    public static readonly NoLock Instance = new();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>
/// A Postgres SESSION advisory lock held on its own dedicated connection (so it spans whatever transactions the job opens),
/// released explicitly (the pooled connection would otherwise keep it) and automatically if the process dies (the
/// connection closes). Needs a direct or session-pooled connection — not PgBouncer transaction pooling (ADR-0032 note).
/// </summary>
internal sealed class PostgresRunLock : IAsyncDisposable
{
    private readonly Npgsql.NpgsqlConnection _connection;
    private readonly string _key;

    private PostgresRunLock(Npgsql.NpgsqlConnection connection, string key)
    {
        _connection = connection;
        _key = key;
    }

    public static string KeyFor(string jobName) => $"3commerce.job.{jobName}";

    public static async Task<PostgresRunLock?> TryAcquireAsync(string connectionString, string jobName, CancellationToken ct)
    {
        var connection = new Npgsql.NpgsqlConnection(connectionString);
        try
        {
            await connection.OpenAsync(ct);
            await using var cmd = new Npgsql.NpgsqlCommand("SELECT pg_try_advisory_lock(hashtext(@k))", connection);
            cmd.Parameters.AddWithValue("k", KeyFor(jobName));
            if ((bool)(await cmd.ExecuteScalarAsync(ct))!)
            {
                return new PostgresRunLock(connection, KeyFor(jobName));
            }
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }

        await connection.DisposeAsync();
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await using var cmd = new Npgsql.NpgsqlCommand("SELECT pg_advisory_unlock(hashtext(@k))", _connection);
            cmd.Parameters.AddWithValue("k", _key);
            await cmd.ExecuteScalarAsync(CancellationToken.None);
        }
        catch
        {
            // The connection is broken: closing it ends the session, which releases the lock server-side.
            Npgsql.NpgsqlConnection.ClearPool(_connection);
        }

        await _connection.DisposeAsync();
    }
}

/// <summary>EF-backed job-run store (mt6_3). Register one per service as <c>EfJobRunStore&lt;MyDbContext&gt;</c>.</summary>
public sealed class EfJobRunStore<TContext>(TContext db) : IJobRunStore
    where TContext : DbContext
{
    public void Add(JobRun run) => db.Set<JobRun>().Add(run);

    public Task SaveAsync(CancellationToken ct) => db.SaveChangesAsync(ct);

    public async ValueTask<IAsyncDisposable?> TryAcquireRunLockAsync(string jobName, CancellationToken ct)
    {
        // Only a real Postgres has the lock; any other provider (tests) runs unguarded.
        if (!db.Database.IsNpgsql() || db.Database.GetConnectionString() is not { Length: > 0 } cs)
        {
            return NoLock.Instance;
        }

        return await PostgresRunLock.TryAcquireAsync(cs, jobName, ct);
    }

    public Task<List<JobRun>> RecentAsync(string? jobName, int take, CancellationToken ct) =>
        db.Set<JobRun>().AsNoTracking()
            .Where(r => jobName == null || r.JobName == jobName)
            .OrderByDescending(r => r.StartedAt)
            .Take(take)
            .ToListAsync(ct);
}

/// <summary>
/// Runs a scheduled job and records its <see cref="JobRun"/> (mt6_3). A job failure is captured (status
/// Failed + error) and NOT rethrown, so one bad run never tears down the scheduler — the next cron tick
/// (or a retry) tries again.
/// </summary>
public sealed class JobExecutor(
    IJobRunStore store,
    TimeProvider clock,
    ILogger<JobExecutor> logger,
    MassTransit.IPublishEndpoint? publisher = null,
    Microsoft.Extensions.Options.IOptions<QuartzSchedulerOptions>? schedulerOptions = null,
    SchedulerIdentity? identity = null)
{
    public async Task<JobRun> ExecuteAsync(IScheduledJob job, CancellationToken ct)
    {
        // Single-flight across processes (audit C4, ADR-0090): a second pod (rolling deploy overlap, scale-out) skips the fire.
        var runLock = await store.TryAcquireRunLockAsync(job.Name, ct);
        if (runLock is null)
        {
            logger.LogInformation("Scheduled job {JobName} skipped: another instance is already running it", job.Name);
            var skipped = JobRun.Start(job.Name, clock.GetUtcNow());
            skipped.Succeed(clock.GetUtcNow());
            return skipped; // not persisted: the instance that holds the lock records the run
        }

        await using (runLock)
        {
            return await RunLockedAsync(job, ct);
        }
    }

    private async Task<JobRun> RunLockedAsync(IScheduledJob job, CancellationToken ct)
    {
        var run = JobRun.Start(job.Name, clock.GetUtcNow());
        store.Add(run);
        await store.SaveAsync(ct); // mark Running before the work starts

        // Bounded retry (mt6_3): a transient failure is retried up to MaxJobRetries times before the run is
        // recorded Failed, so a blip doesn't wait a whole cron cycle to recover. 0 retries = original behaviour.
        var maxRetries = Math.Max(0, schedulerOptions?.Value.MaxJobRetries ?? 0);
        var retryDelay = TimeSpan.FromSeconds(Math.Max(0, schedulerOptions?.Value.RetryDelaySeconds ?? 0));
        Exception? lastError = null;
        for (var attempt = 0; attempt <= maxRetries; attempt++)
        {
            try
            {
                await job.ExecuteAsync(ct);
                lastError = null;
                break;
            }
            catch (Exception ex)
            {
                lastError = ex;
                logger.LogWarning(ex, "Scheduled job {JobName} attempt {Attempt}/{Total} failed", job.Name, attempt + 1, maxRetries + 1);
                if (attempt < maxRetries && retryDelay > TimeSpan.Zero)
                {
                    await Task.Delay(retryDelay, ct);
                }
            }
        }

        if (lastError is null)
        {
            run.Succeed(clock.GetUtcNow());
        }
        else
        {
            run.Fail(clock.GetUtcNow(), lastError.Message);
            logger.LogError(lastError, "Scheduled job {JobName} failed after {Attempts} attempt(s)", job.Name, maxRetries + 1);
        }

        // Project to the central Workflow service when a publisher is wired (tests run without one).
        // A scoped IPublishEndpoint only STAGES to the EF outbox; the message is sent when the store's
        // DbContext saves. So publish BEFORE the final SaveAsync — otherwise the staged JobRunRecorded is
        // discarded when the scope disposes (no SaveChanges follows it), and Mission Control's run history
        // stays empty even though every run is recorded locally.
        if (publisher is not null)
        {
            await publisher.Publish(new JobRunRecorded(run.Id, run.JobName, run.Status.ToString(), run.StartedAt, run.CompletedAt, run.Error, identity?.ServiceName), ct);
        }

        await store.SaveAsync(ct); // persists the run's final status AND flushes the staged outbox message

        return run;
    }
}
