using System.Diagnostics.Metrics;
using MassTransit.EntityFrameworkCoreIntegration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;

/// <summary>
/// The transactional outbox's backlog as metrics (audit C3, ADR-0089) — the "Outbox backlog" alert. Every write that
/// publishes goes through the EF transactional outbox, so a broker that is down, a stuck delivery service or a poison
/// message shows up here first: rows wait in <c>&lt;schema&gt;."OutboxMessage"</c> instead of reaching RabbitMQ.
/// MassTransit's own meter only counts sends and deliveries, which a restart resets independently, so the backlog is
/// read from the table itself:
/// <list type="bullet">
/// <item><c>messaging_outbox_pending</c> — messages due for delivery (not scheduled for later);</item>
/// <item><c>messaging_outbox_oldest_age_seconds</c> — how long the oldest of them has waited (0 when none). A burst
/// (a catalog import) raises the count but drains in seconds; age is what the alert keys on.</item>
/// </list>
/// </summary>
public static class OutboxBacklogMetrics
{
    public const string MeterName = "3commerce.messaging";

    /// <summary>How often each service samples its outbox (two indexed aggregates over a table that is normally empty).</summary>
    public static readonly TimeSpan Period = TimeSpan.FromSeconds(30);

    private static readonly Meter Meter = new(MeterName);

    private static readonly Gauge<long> Pending = Meter.CreateGauge<long>(
        "messaging_outbox_pending",
        description: "Transactional-outbox messages due for delivery to the broker, at the last sample.");

    private static readonly Gauge<double> OldestAge = Meter.CreateGauge<double>(
        "messaging_outbox_oldest_age_seconds",
        description: "Seconds the oldest due outbox message has waited for delivery (0 when the outbox is empty), at the last sample.");

    /// <summary>Reads the backlog of <typeparamref name="TDbContext"/>'s outbox and records both gauges.</summary>
    public static async Task<(long Pending, double OldestAgeSeconds)> SampleAsync<TDbContext>(
        TDbContext db, DateTime utcNow, CancellationToken ct)
        where TDbContext : DbContext
    {
        var due = db.Set<OutboxMessage>().AsNoTracking().Where(m => m.EnqueueTime == null || m.EnqueueTime <= utcNow);
        var pending = await due.LongCountAsync(ct);
        var oldest = pending == 0 ? null : await due.MinAsync(m => (DateTime?)m.SentTime, ct);
        var age = oldest is { } sent ? Math.Max(0, (utcNow - sent).TotalSeconds) : 0;
        Pending.Record(pending);
        OldestAge.Record(age);
        return (pending, age);
    }
}

/// <summary>Samples the service's outbox every <see cref="OutboxBacklogMetrics.Period"/> (registered by AddServiceBus).</summary>
internal sealed class OutboxBacklogSampler<TDbContext>(
    IServiceScopeFactory scopes, TimeProvider time, ILogger<OutboxBacklogSampler<TDbContext>> logger) : BackgroundService
    where TDbContext : DbContext
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(OutboxBacklogMetrics.Period, time);
        do
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<TDbContext>();
                await OutboxBacklogMetrics.SampleAsync(db, time.GetUtcNow().UtcDateTime, stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // The database being down is the readiness check's alert; this one just has no new sample.
                logger.LogDebug(ex, "Outbox backlog sample failed");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
