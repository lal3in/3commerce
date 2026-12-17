using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Infrastructure;
using ThreeCommerce.Payments.Infrastructure.Consumers;
using ThreeCommerce.Payments.Infrastructure.Providers;

namespace ThreeCommerce.Payments.Tests;

/// <summary>
/// A webhook that overtakes its payment (ADR-0075, audit A5 / messaging F3). An event for an intent no Payment carries yet
/// is never recorded as processed: it is parked and answered <see cref="WebhookOutcome.Deferred"/> (the endpoint's 409) so
/// the provider redelivers it, and the redelivery books it exactly once. An event that carries its order attaches to the
/// order's payment still waiting for its intent. Past the retry window an unknown intent is accepted unmatched, and parked
/// events the provider stopped redelivering are purged — the backlog stays bounded. On the authorization side the
/// Payment row is written before the provider is called, and a row left without its intent is completed by the retry.
/// </summary>
public class EarlyWebhookTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 4, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task An_event_for_an_unknown_intent_is_deferred_unrecorded_then_booked_once_on_redelivery()
    {
        var (db, clock, publisher, _) = Setup();
        var orderId = Guid.CreateVersion7();
        var ev = Succeeded("evt_early_1", "pi_early_1");

        Assert.Equal(WebhookOutcome.Deferred, await Processor(db, clock, publisher).ProcessAsync(ev, default));
        clock.Now = T0.AddMinutes(1);
        Assert.Equal(WebhookOutcome.Deferred, await Processor(db, clock, publisher).ProcessAsync(ev, default));

        // Not recorded as processed — only parked, with its delivery count.
        Assert.False(await db.WebhookInbox.AnyAsync());
        var parked = Assert.Single(await db.UnmatchedWebhookEvents.ToListAsync());
        Assert.Equal(("pi_early_1", 2, T0, T0.AddMinutes(1)), (parked.PaymentIntentId, parked.Attempts, parked.FirstSeenAt, parked.LastSeenAt));
        Assert.Empty(publisher.Published);

        // The authorization writes the intent id; the provider's next delivery books the sale.
        db.Payments.Add(OrderPayment(orderId, "pi_early_1"));
        await db.SaveChangesAsync();
        clock.Now = T0.AddMinutes(5);
        Assert.Equal(WebhookOutcome.Processed, await Processor(db, clock, publisher).ProcessAsync(ev, default));

        Assert.Equal(PaymentStatus.Succeeded, (await db.Payments.SingleAsync(p => p.OrderId == orderId)).Status);
        Assert.Equal(1, await db.JournalEntries.CountAsync(e => e.Reference == orderId.ToString()));
        Assert.Single(publisher.Published.OfType<PaymentSucceeded>());
        Assert.False(await db.UnmatchedWebhookEvents.AnyAsync());
        Assert.True(await db.WebhookInbox.AnyAsync(x => x.EventId == "evt_early_1"));

        // A duplicate is still processed exactly once.
        Assert.Equal(WebhookOutcome.Duplicate, await Processor(db, clock, publisher).ProcessAsync(ev, default));
        Assert.Equal(1, await db.JournalEntries.CountAsync(e => e.Reference == orderId.ToString()));
        Assert.Single(publisher.Published.OfType<PaymentSucceeded>());
    }

    [Fact]
    public async Task An_event_carrying_its_order_attaches_to_the_payment_still_waiting_for_its_intent()
    {
        var (db, clock, publisher, _) = Setup();
        var orderId = Guid.CreateVersion7();
        db.Payments.Add(OrderPayment(orderId, intentId: string.Empty)); // committed before the provider call; intent not yet written
        await db.SaveChangesAsync();

        var outcome = await Processor(db, clock, publisher).ProcessAsync(Succeeded("evt_meta_1", "pi_meta_1", orderId), default);

        Assert.Equal(WebhookOutcome.Processed, outcome);
        var payment = await db.Payments.SingleAsync(p => p.OrderId == orderId);
        Assert.Equal(("pi_meta_1", PaymentStatus.Succeeded), (payment.PaymentIntentId, payment.Status));
        Assert.Equal(1, await db.JournalEntries.CountAsync(e => e.Reference == orderId.ToString()));
        Assert.Equal("pi_meta_1", Assert.Single(publisher.Published.OfType<PaymentSucceeded>()).PaymentIntentId);
        Assert.False(await db.UnmatchedWebhookEvents.AnyAsync());
    }

    [Fact]
    public async Task An_order_reference_never_takes_over_a_payment_that_already_has_its_intent()
    {
        var (db, clock, publisher, _) = Setup();
        var orderId = Guid.CreateVersion7();
        db.Payments.Add(OrderPayment(orderId, "pi_recorded"));
        await db.SaveChangesAsync();

        var outcome = await Processor(db, clock, publisher).ProcessAsync(Succeeded("evt_other_1", "pi_other", orderId), default);

        Assert.Equal(WebhookOutcome.Deferred, outcome);
        var payment = await db.Payments.SingleAsync(p => p.OrderId == orderId);
        Assert.Equal(("pi_recorded", PaymentStatus.Pending), (payment.PaymentIntentId, payment.Status));
        Assert.Empty(publisher.Published);
    }

    [Fact]
    public async Task Past_the_retry_window_an_unknown_intent_is_accepted_unmatched_and_logged()
    {
        var (db, clock, publisher, log) = Setup();
        var ev = Succeeded("evt_foreign_1", "pi_foreign_1");
        Assert.Equal(WebhookOutcome.Deferred, await Processor(db, clock, publisher, log).ProcessAsync(ev, default));

        clock.Now = T0.AddHours(24);
        Assert.Equal(WebhookOutcome.AcceptedUnmatched, await Processor(db, clock, publisher, log).ProcessAsync(ev, default));

        Assert.True(await db.WebhookInbox.AnyAsync(x => x.EventId == "evt_foreign_1"));
        Assert.False(await db.UnmatchedWebhookEvents.AnyAsync());
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("pi_foreign_1") && e.Message.Contains("UNMATCHED"));
        Assert.Empty(publisher.Published);

        // Recorded now, so a further delivery is a duplicate, not another round of retries.
        Assert.Equal(WebhookOutcome.Duplicate, await Processor(db, clock, publisher, log).ProcessAsync(ev, default));
    }

    [Fact]
    public async Task The_retry_window_is_configurable()
    {
        var (db, clock, publisher, log) = Setup();
        var config = PaymentTestSupport.Config(("Payments:Webhooks:UnmatchedRetryWindowHours", "0"));

        var outcome = await Processor(db, clock, publisher, log, config).ProcessAsync(Succeeded("evt_now_1", "pi_now_1"), default);

        Assert.Equal(WebhookOutcome.AcceptedUnmatched, outcome);
        Assert.True(await db.WebhookInbox.AnyAsync(x => x.EventId == "evt_now_1"));
    }

    [Fact]
    public async Task Parked_events_the_provider_stopped_redelivering_are_purged_so_the_backlog_stays_bounded()
    {
        var (db, clock, publisher, log) = Setup();
        Assert.Equal(WebhookOutcome.Deferred, await Processor(db, clock, publisher, log).ProcessAsync(Succeeded("evt_gone_1", "pi_gone_1"), default));

        clock.Now = T0.AddHours(25); // the provider never came back with evt_gone_1
        Assert.Equal(WebhookOutcome.Deferred, await Processor(db, clock, publisher, log).ProcessAsync(Succeeded("evt_new_1", "pi_new_1"), default));

        Assert.Equal("evt_new_1", Assert.Single(await db.UnmatchedWebhookEvents.ToListAsync()).EventId);
        Assert.Contains(log.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("pi_gone_1") && e.Message.Contains("purged"));
        Assert.False(await db.WebhookInbox.AnyAsync());
    }

    [Fact]
    public async Task A_failure_event_for_a_known_charge_attempt_is_recorded_never_parked()
    {
        var (db, clock, publisher, _) = Setup();
        db.SubscriptionChargeAttempts.Add(new SubscriptionChargeAttempt
        {
            Id = Guid.CreateVersion7(),
            SubscriptionId = Guid.CreateVersion7(),
            IdempotencyKey = "renew-attempt-1",
            Currency = "EUR",
            AmountMinor = 1_000,
            PaymentIntentId = "pi_attempt_1",
            Outcome = nameof(PaymentOutcome.RequiresAction),
            CreatedAt = T0,
        });
        await db.SaveChangesAsync();

        var outcome = await Processor(db, clock, publisher).ProcessAsync(
            new PaymentWebhookEvent("evt_att_1", PaymentWebhookKind.PaymentFailed, "pi_attempt_1", 1_000, 0, "declined"), default);

        Assert.Equal(WebhookOutcome.Processed, outcome);
        Assert.True(await db.WebhookInbox.AnyAsync(x => x.EventId == "evt_att_1"));
        Assert.False(await db.UnmatchedWebhookEvents.AnyAsync());
    }

    [Fact]
    public async Task The_payment_is_written_before_the_provider_is_called_and_gets_its_intent_after()
    {
        var name = Guid.NewGuid().ToString();
        var orderId = Guid.CreateVersion7();
        Payment? seenDuringCall = null;
        var stripe = new RecordingProvider
        {
            ProviderKey = "stripe",
            OnAuthorize = _ =>
            {
                using var probe = NewDb(name); // another context: what a concurrent webhook would see
                seenDuringCall = probe.Payments.AsNoTracking().SingleOrDefault(p => p.OrderId == orderId);
            },
        };

        var result = await AuthorizeAsync(name, stripe, new AuthorizePayment(orderId, 5_000, "EUR", orderId.ToString(), TaxMinor: 400));

        Assert.NotNull(seenDuringCall);
        Assert.Equal((PaymentStatus.Pending, string.Empty, 5_000L, 400L), (seenDuringCall.Status, seenDuringCall.PaymentIntentId, seenDuringCall.AmountMinor, seenDuringCall.TaxMinor));
        Assert.Equal("pi_rec_1", result.PaymentIntentId);
        await using var check = NewDb(name);
        var payment = await check.Payments.SingleAsync(p => p.OrderId == orderId);
        Assert.Equal(("pi_rec_1", PaymentStatus.Pending), (payment.PaymentIntentId, payment.Status));
    }

    [Fact]
    public async Task A_payment_left_without_its_intent_is_completed_by_the_redelivered_authorization()
    {
        // The first try committed the row, then died before the intent id was written (a crash, a lost connection):
        // the redelivered AuthorizePayment re-asks the provider with the row's parameters and fills the intent in.
        var name = Guid.NewGuid().ToString();
        var orderId = Guid.CreateVersion7();
        await using (var db = NewDb(name))
        {
            db.Payments.Add(OrderPayment(orderId, intentId: string.Empty));
            await db.SaveChangesAsync();
        }

        var stripe = new RecordingProvider { ProviderKey = "stripe" };
        var result = await AuthorizeAsync(name, stripe, new AuthorizePayment(orderId, 5_000, "EUR", orderId.ToString()));

        var request = Assert.Single(stripe.Requests);
        Assert.Equal((orderId.ToString(), 5_000L, "EUR"), (request.IdempotencyKey, request.AmountMinor, request.Currency));
        Assert.Equal("pi_rec_1", result.PaymentIntentId);
        await using var check = NewDb(name);
        Assert.Equal("pi_rec_1", (await check.Payments.SingleAsync(p => p.OrderId == orderId)).PaymentIntentId);
    }

    private static (PaymentsDbContext Db, MutableClock Clock, RecordingPublisher Publisher, ListLogger<PaymentEventProcessor> Log) Setup() =>
        (NewDb(Guid.NewGuid().ToString()), new MutableClock { Now = T0 }, new RecordingPublisher(), new ListLogger<PaymentEventProcessor>());

    private static PaymentsDbContext NewDb(string name) =>
        new(new DbContextOptionsBuilder<PaymentsDbContext>().UseInMemoryDatabase(name).Options);

    private static PaymentEventProcessor Processor(
        PaymentsDbContext db, MutableClock clock, RecordingPublisher publisher, ListLogger<PaymentEventProcessor>? log = null,
        IConfiguration? config = null)
    {
        var rail = new RecordingProvider();
        var modes = new PaymentModeResolver(PaymentTestSupport.Config(("Payments:Mode", "Sandbox")), PaymentTestSupport.Env(Environments.Development));
        return new PaymentEventProcessor(
            db, publisher, new NoDedupe(), clock, log ?? new ListLogger<PaymentEventProcessor>(),
            new SubscriptionService(db, new SingleProviderRegistry(rail), modes, clock, new ListLogger<SubscriptionService>(), publisher, new RecordingAudit()),
            UsageBilling.For(db, rail, clock, publisher),
            CancelledOrders.For(db, publisher),
            config ?? PaymentTestSupport.Config());
    }

    private static PaymentWebhookEvent Succeeded(string eventId, string intentId, Guid? orderId = null) =>
        new(eventId, PaymentWebhookKind.PaymentSucceeded, intentId, 5_000, 0, null, OrderId: orderId);

    private static Payment OrderPayment(Guid orderId, string intentId) => new()
    {
        Id = Guid.CreateVersion7(),
        OrderId = orderId,
        PaymentIntentId = intentId,
        AmountMinor = 5_000,
        Currency = "EUR",
        Status = PaymentStatus.Pending,
        CreatedAt = T0,
    };

    private static async Task<AuthorizePaymentResult> AuthorizeAsync(string name, RecordingProvider stripe, AuthorizePayment message)
    {
        IConfiguration config = PaymentTestSupport.Config(("Payments:Mode", "Sandbox"));
        var modes = new PaymentModeResolver(config, PaymentTestSupport.Env(Environments.Development));
        await using var services = new ServiceCollection()
            .AddDbContext<PaymentsDbContext>(o => o.UseInMemoryDatabase(name))
            .AddSingleton(config)
            .AddSingleton(modes)
            .AddSingleton<IPaymentProviderRegistry>(new PaymentProviderRegistry([stripe], modes))
            .AddSingleton(TimeProvider.System)
            .AddLogging()
            .AddMassTransitTestHarness(x => x.AddConsumer<AuthorizePaymentConsumer>())
            .BuildServiceProvider(true);
        var harness = services.GetRequiredService<ITestHarness>();
        await harness.Start();
        try
        {
            return (await harness.GetRequestClient<AuthorizePayment>().GetResponse<AuthorizePaymentResult>(message)).Message;
        }
        finally
        {
            await harness.Stop();
        }
    }

    private sealed class MutableClock : TimeProvider
    {
        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;
    }
}
