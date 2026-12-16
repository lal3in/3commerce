using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using MassTransit.EntityFrameworkCoreIntegration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Testcontainers.PostgreSql;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;
using ThreeCommerce.BuildingBlocks.Infrastructure.Web;
using ThreeCommerce.BuildingBlocks.Observability;
using ThreeCommerce.Payments.Domain.Ledger;
using ThreeCommerce.Payments.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>Captures the measurements of one meter (static meters are process-wide, so assertions look for their own values).</summary>
internal sealed class MeterRecorder : IDisposable
{
    private readonly MeterListener _listener = new();

    public MeterRecorder(string meterName)
    {
        _listener.InstrumentPublished = (instrument, listener) =>
        {
            if (instrument.Meter.Name == meterName)
            {
                listener.EnableMeasurementEvents(instrument);
            }
        };
        _listener.SetMeasurementEventCallback<int>((i, v, tags, _) => Add(i, v, tags));
        _listener.SetMeasurementEventCallback<long>((i, v, tags, _) => Add(i, v, tags));
        _listener.SetMeasurementEventCallback<double>((i, v, tags, _) => Add(i, v, tags));
        _listener.Start();
    }

    public ConcurrentQueue<(string Name, double Value, Dictionary<string, object?> Tags)> Measurements { get; } = new();

    public bool Has(string name, double value, string? tag = null, object? tagValue = null) =>
        Measurements.Any(m => m.Name == name && m.Value == value
            && (tag is null || (m.Tags.TryGetValue(tag, out var t) && Equals(t, tagValue))));

    public void Dispose() => _listener.Dispose();

    private void Add(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
    {
        var map = new Dictionary<string, object?>();
        foreach (var tag in tags)
        {
            map[tag.Key] = tag.Value;
        }

        Measurements.Enqueue((instrument.Name, value, map));
    }
}

/// <summary>
/// The metrics behind the C3 alert rules (ADR-0089) that the services emit themselves. Unit lane — no Docker.
/// </summary>
public sealed class OpsAlertMetricsTests
{
    [Fact]
    public void A_failing_health_check_reports_not_ready_and_names_the_check()
    {
        using var recorder = new MeterRecorder(HealthMetrics.MeterName);
        var entries = new Dictionary<string, HealthReportEntry>
        {
            ["c3-probe-db"] = new(HealthStatus.Unhealthy, "down", TimeSpan.Zero, null, null),
            ["c3-probe-bus"] = new(HealthStatus.Degraded, "slow", TimeSpan.Zero, null, null),
        };

        HealthMetrics.Record(new HealthReport(entries, TimeSpan.Zero));

        Assert.True(recorder.Has("service_health_ready", 0));
        Assert.True(recorder.Has("service_health_check_ready", 0, "check", "c3-probe-db"));
        // Degraded still answers /health/ready with 200, so it counts as ready.
        Assert.True(recorder.Has("service_health_check_ready", 1, "check", "c3-probe-bus"));
    }

    [Fact]
    public void A_process_without_checks_reports_ready_as_a_heartbeat()
    {
        using var recorder = new MeterRecorder(HealthMetrics.MeterName);

        HealthMetrics.Record(new HealthReport(new Dictionary<string, HealthReportEntry>(), TimeSpan.Zero));

        Assert.True(recorder.Has("service_health_ready", 1));
    }

    [Fact]
    public void AddServiceHealth_publishes_the_readiness_gauge_every_30_seconds_once()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddServiceHealth<HealthProbeDbContext>();
        services.AddHealthMetrics(); // a second registration (gateway-style) must not double-publish
        using var provider = services.BuildServiceProvider();

        Assert.Single(provider.GetServices<IHealthCheckPublisher>());
        var options = provider.GetRequiredService<IOptions<HealthCheckPublisherOptions>>().Value;
        Assert.Equal(HealthMetrics.Period, options.Period);
        Assert.Equal(TimeSpan.FromSeconds(30), options.Period);
    }

    [Fact]
    public async Task AddServiceBus_samples_the_outbox_backlog()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddServiceBus<HealthProbeDbContext>(new ConfigurationBuilder().Build());
        await using var provider = services.BuildServiceProvider();

        Assert.Single(provider.GetServices<IHostedService>(),
            s => s.GetType().Name.StartsWith("OutboxBacklogSampler", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(RefundFailureReason.NoCapturedPayment, "no_captured_payment")]
    [InlineData(RefundFailureReason.AmountExceedsRemaining, "amount_exceeds_remaining")]
    [InlineData(RefundFailureReason.ProviderDeclined, "provider_declined")]
    [InlineData(RefundFailureReason.PaymentDisputed, "payment_disputed")]
    public void A_failed_refund_is_counted_with_its_reason(RefundFailureReason reason, string label)
    {
        using var recorder = new MeterRecorder(PaymentWebhookMetrics.MeterName);

        PaymentOutcomeMetrics.RecordRefundFailed(reason);

        Assert.Contains(recorder.Measurements, m => m.Name == "payments_refund_outcome_total"
            && Equals(m.Tags["outcome"], "failed") && Equals(m.Tags["reason"], label));
    }

    private sealed class HealthProbeDbContext(DbContextOptions<HealthProbeDbContext> options) : DbContext(options);
}

/// <summary>
/// The trial balance and the outbox backlog against a real Postgres with the Payments migrations (ADR-0089).
/// </summary>
[Trait("Category", "Integration")]
public sealed class OpsAlertMetricsIntegrationTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18").Build();

    public async Task InitializeAsync()
    {
        await _postgres.StartAsync();
        await using var db = NewContext();
        await db.Database.MigrateAsync();
    }

    public async Task DisposeAsync() => await _postgres.DisposeAsync();

    private PaymentsDbContext NewContext() =>
        new(new DbContextOptionsBuilder<PaymentsDbContext>().UseNpgsql(_postgres.GetConnectionString()).Options);

    [Fact]
    public async Task Trial_balance_is_zero_per_currency_and_reports_a_broken_ledger()
    {
        using var recorder = new MeterRecorder(PaymentWebhookMetrics.MeterName);
        await using var db = NewContext();
        var now = DateTimeOffset.UtcNow;
        // XTS/XXX: ISO 4217's codes reserved for testing, so no other test's gauge values can match.
        db.JournalEntries.Add(Ledger.Sale(Guid.CreateVersion7(), 11_900, 1_900, 350, "XTS", now));
        db.JournalEntries.Add(Ledger.Sale(Guid.CreateVersion7(), 5_000, 0, 120, "XXX", now));
        await db.SaveChangesAsync();

        var balanced = await PaymentOutcomeMetrics.TrialBalanceAsync(db, CancellationToken.None);

        Assert.Equal(0, balanced["XTS"]);
        Assert.Equal(0, balanced["XXX"]);
        Assert.True(recorder.Has("payments_ledger_imbalance_minor", 0, "currency", "XTS"));

        // Break the ledger the way only a bypass can: the per-entry balance trigger off, a lone debit written by hand.
        var entryId = (await db.JournalEntries.FirstAsync(e => e.Currency == "XTS")).Id;
        await db.Database.ExecuteSqlRawAsync("""ALTER TABLE payments."JournalLines" DISABLE TRIGGER trg_ledger_balance""");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO payments."JournalLines" ("Id", "EntryId", "AccountCode", "Currency", "DebitMinor", "CreditMinor")
            VALUES ({Guid.CreateVersion7()}, {entryId}, {Accounts.CashStripe}, 'XTS', 100, 0)
            """);

        var broken = await PaymentOutcomeMetrics.TrialBalanceAsync(db, CancellationToken.None);

        Assert.Equal(100, broken["XTS"]);
        Assert.Equal(0, broken["XXX"]);
        Assert.True(recorder.Has("payments_ledger_imbalance_minor", 100, "currency", "XTS"));
    }

    [Fact]
    public async Task Outbox_backlog_counts_due_messages_and_ages_the_oldest()
    {
        await using var db = NewContext();
        var now = DateTime.UtcNow;

        var empty = await OutboxBacklogMetrics.SampleAsync(db, now, CancellationToken.None);
        Assert.Equal((0L, 0d), empty);

        var outboxId = Guid.CreateVersion7();
        db.Set<OutboxState>().Add(new OutboxState { OutboxId = outboxId, LockId = Guid.CreateVersion7(), Created = now });
        db.Set<OutboxMessage>().AddRange(
            Message(outboxId, sent: now.AddMinutes(-10), enqueue: null),
            Message(outboxId, sent: now.AddMinutes(-1), enqueue: null),
            Message(outboxId, sent: now.AddMinutes(-30), enqueue: now.AddHours(1))); // scheduled for later: not a backlog
        await db.SaveChangesAsync();

        var (pending, age) = await OutboxBacklogMetrics.SampleAsync(db, now, CancellationToken.None);

        Assert.Equal(2, pending);
        Assert.InRange(age, 599, 601);
    }

    private static OutboxMessage Message(Guid outboxId, DateTime sent, DateTime? enqueue) => new()
    {
        MessageId = Guid.CreateVersion7(),
        OutboxId = outboxId,
        SentTime = sent,
        EnqueueTime = enqueue,
        ContentType = "application/json",
        MessageType = "urn:message:Test",
        Body = "{}",
    };
}
