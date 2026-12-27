using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Infrastructure.Scheduling;
using ThreeCommerce.Workflow.Infrastructure;

namespace ThreeCommerce.Workflow.Tests;

/// <summary>
/// The two Workflow projections Mission Control reads (audit E15: no test named them): <see cref="JobRunRecordedConsumer"/>
/// upserts a run by id — a redelivered or later "completed" record updates the one row — and
/// <see cref="ScheduledJobDescriptorConsumer"/> keeps one registry row per (service, job), the latest descriptor winning.
/// </summary>
public sealed class WorkflowProjectionConsumerTests
{
    [Fact]
    public async Task A_run_is_one_row_updated_by_its_later_records()
    {
        await using var flow = await Flow.StartAsync();
        var id = Guid.CreateVersion7();
        var started = DateTimeOffset.UtcNow;

        await flow.PublishAsync(new JobRunRecorded(id, "checkout-expiry", "Running", started, null, null, "ordering"));
        await flow.PublishAsync(new JobRunRecorded(id, "checkout-expiry", "Failed", started, started.AddSeconds(3), "boom"), expectedConsumed: 2);

        await using var db = flow.Db();
        var run = Assert.Single(await db.Runs.ToListAsync());
        // A later record without a service keeps the known one.
        Assert.Equal((id, "Failed", "boom", "ordering"), (run.Id, run.Status, run.Error, run.Service));
        Assert.NotNull(run.CompletedAt);
    }

    [Fact]
    public async Task The_registry_keeps_one_row_per_service_job_with_the_latest_schedule()
    {
        await using var flow = await Flow.StartAsync();
        var next = DateTimeOffset.UtcNow.AddHours(1);

        await flow.PublishAsync(new ScheduledJobDescriptor("payments", "daily-journal", "0 2 * * *", false, next));
        await flow.PublishAsync(new ScheduledJobDescriptor("usage", "daily-journal", "0 3 * * *", false, next), expectedConsumed: 2);
        await flow.PublishAsync(new ScheduledJobDescriptor("payments", "daily-journal", "0 4 * * *", true, null), expectedConsumed: 3);

        await using var db = flow.Db();
        var rows = (await db.ScheduledJobs.ToListAsync()).OrderBy(j => j.Service).ToList();
        Assert.Equal(
            [("payments", "0 4 * * *", true), ("usage", "0 3 * * *", false)],
            rows.Select(j => (j.Service, j.Cron, j.Paused)).ToArray());
        Assert.Null(rows[0].NextFireUtc);
    }

    private sealed class Flow : IAsyncDisposable
    {
        private readonly string _name = Guid.NewGuid().ToString();
        private ServiceProvider _services = null!;
        private ITestHarness _harness = null!;

        public static async Task<Flow> StartAsync()
        {
            var flow = new Flow();
            flow._services = new ServiceCollection()
                .AddDbContext<WorkflowDbContext>(o => o.UseInMemoryDatabase(flow._name))
                .AddLogging()
                .AddMassTransitTestHarness(x =>
                {
                    x.AddConsumer<JobRunRecordedConsumer>();
                    x.AddConsumer<ScheduledJobDescriptorConsumer>();
                })
                .BuildServiceProvider(true);
            flow._harness = flow._services.GetRequiredService<ITestHarness>();
            await flow._harness.Start();
            return flow;
        }

        public WorkflowDbContext Db() => new(new DbContextOptionsBuilder<WorkflowDbContext>().UseInMemoryDatabase(_name).Options);

        /// <summary>Publishes and waits until <paramref name="expectedConsumed"/> messages of that type were consumed in total.</summary>
        public async Task PublishAsync<T>(T message, int expectedConsumed = 1) where T : class
        {
            await _harness.Bus.Publish(message);
            for (var i = 0; i < 200 && (await _harness.Consumed.SelectAsync<T>().Count()) < expectedConsumed; i++)
            {
                await Task.Delay(25);
            }

            Assert.Equal(expectedConsumed, (await _harness.Consumed.SelectAsync<T>().Count()));
            Assert.False(await _harness.Published.Any<Fault<T>>(), $"{typeof(T).Name} faulted");
        }

        public async ValueTask DisposeAsync()
        {
            await _harness.Stop();
            await _services.DisposeAsync();
        }
    }
}
