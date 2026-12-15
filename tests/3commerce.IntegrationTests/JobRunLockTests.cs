using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Testcontainers.PostgreSql;
using ThreeCommerce.BuildingBlocks.Infrastructure.Scheduling;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// A scheduled job runs in ONE process at a time (ADR-0090, audit C4): Quartz's [DisallowConcurrentExecution] only holds
/// within a process, so a rolling deploy (old + new pod) or a scaled-out service could fire a cron tick twice. The executor
/// takes a Postgres session advisory lock per job on its own connection; the second process skips its fire.
/// </summary>
[Trait("Category", "Integration")]
public class JobRunLockTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18").Build();

    private sealed class LockDb(DbContextOptions<LockDb> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => modelBuilder.ConfigureJobRuns();
    }

    private sealed class BlockingJob(string name, TaskCompletionSource started, TaskCompletionSource release) : IScheduledJob
    {
        public int Runs;
        public string Name => name;
        public string CronSchedule => "0 * * * * ?";

        public async Task ExecuteAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref Runs);
            started.TrySetResult();
            await release.Task.WaitAsync(ct);
        }
    }

    private static BlockingJob Instant(string name)
    {
        var release = new TaskCompletionSource();
        release.SetResult();
        return new BlockingJob(name, new(), release);
    }

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        await using var db = NewDb();
        await db.Database.EnsureCreatedAsync();
    }

    public Task DisposeAsync() => _postgres.DisposeAsync().AsTask();

    private LockDb NewDb() => new(new DbContextOptionsBuilder<LockDb>().UseNpgsql(_postgres.GetConnectionString()).Options);

    private static JobExecutor ExecutorOver(LockDb db) =>
        new(new EfJobRunStore<LockDb>(db), TimeProvider.System, NullLogger<JobExecutor>.Instance);

    [Fact]
    public async Task A_second_process_skips_a_job_that_is_already_running_and_the_job_is_runnable_again_afterwards()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = new BlockingJob("renewals", started, release);
        await using var dbA = NewDb();
        await using var dbB = NewDb();

        var running = ExecutorOver(dbA).ExecuteAsync(first, default);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(30));

        // "Process B" fires the same job while A still holds it: skipped, the job body never runs.
        var secondJob = Instant("renewals");
        var skipped = await ExecutorOver(dbB).ExecuteAsync(secondJob, default);
        Assert.Equal(0, secondJob.Runs);
        Assert.Equal(1, first.Runs);
        await using (var check = NewDb())
        {
            Assert.Equal(1, await check.Set<JobRun>().CountAsync()); // the skipped fire left no run row
        }

        // A different job is independent.
        var other = Instant("other-job");
        await ExecutorOver(dbB).ExecuteAsync(other, default);
        Assert.Equal(1, other.Runs);

        release.SetResult();
        var run = await running;
        Assert.Equal(JobRunStatus.Succeeded, run.Status);
        Assert.NotEqual(skipped.Id, run.Id);

        // The lock is released when the run ends: the next tick runs.
        var again = Instant("renewals");
        await ExecutorOver(dbB).ExecuteAsync(again, default);
        Assert.Equal(1, again.Runs);
    }
}
