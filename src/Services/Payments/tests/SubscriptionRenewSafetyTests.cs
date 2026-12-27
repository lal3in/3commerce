using MassTransit;
using MassTransit.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Infrastructure;
using ThreeCommerce.Payments.Infrastructure.Consumers;
using ThreeCommerce.Payments.Infrastructure.Providers;

namespace ThreeCommerce.Payments.Tests;

/// <summary>
/// Subscriptions renew, cancel and refund safely (audit E3, money F13 / F14 / F21, decision D2, ADR-0096):
/// <list type="bullet">
/// <item>an operator's Renew bills a period that has not ended only with the explicit bill-early confirmation, never charges
/// a cancelled subscription, and its audit entry commits in the same SaveChanges as the charge's outcome;</item>
/// <item>a new attempt first cancels an earlier 3-D Secure intent at the provider — settling the period from it when the
/// provider says it already succeeded, and charging nothing while it is still processing;</item>
/// <item>a success for a closed period is booked as a charge of its own and refunded once through the one refund path, the
/// ledger balanced, the subscription untouched;</item>
/// <item>a full refund or a lost chargeback of a recurring purchase cancels its subscription(s) and revokes its access; a
/// partial refund changes nothing.</item>
/// </list>
/// </summary>
public class SubscriptionRenewSafetyTests
{
    private static readonly Guid Tenant = Guid.Parse("0196f000-0000-7000-8000-00000000e3e3");
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    // ---- F13: the operator's Renew ---------------------------------------------------------------------------------

    [Fact]
    public async Task A_period_that_has_not_ended_is_billed_only_with_the_bill_early_confirmation_and_then_once()
    {
        var name = NewName();
        var subscription = await StartAsync(name);
        var provider = new RecordingProvider();
        var audit = new RecordingAudit();

        await using (var db = NewDb(name))
        {
            var refused = await Service(db, provider, audit, Now.AddDays(3)).RenewForOperatorAsync(Tenant, subscription.Id, billEarly: false, NoOp, default);
            Assert.Equal(SubscriptionRenewOutcome.NotDue, refused!.Outcome);
        }

        Assert.Empty(provider.Requests);                                       // nothing charged
        Assert.Empty(await NewDb(name).SubscriptionChargeAttempts.ToListAsync()); // nothing attempted

        await using (var db = NewDb(name))
        {
            var early = await Service(db, provider, audit, Now.AddDays(3)).RenewForOperatorAsync(Tenant, subscription.Id, billEarly: true, NoOp, default);
            Assert.Equal((SubscriptionRenewOutcome.Charged, SubscriptionStatus.Active), (early!.Outcome, early.Subscription.Status));
        }

        Assert.Single(provider.Requests);
        var stored = await NewDb(name).Subscriptions.AsNoTracking().SingleAsync();
        Assert.Equal(subscription.CurrentPeriodEnd.AddMonths(1), stored.CurrentPeriodEnd);

        // A period that HAS ended is charged without the confirmation.
        await using (var db = NewDb(name))
        {
            var due = await Service(db, provider, audit, stored.CurrentPeriodEnd.AddHours(1))
                .RenewForOperatorAsync(Tenant, subscription.Id, billEarly: false, NoOp, default);
            Assert.Equal(SubscriptionRenewOutcome.Charged, due!.Outcome);
        }

        Assert.Equal(2, provider.Requests.Count);
        // Another tenant's subscription is not found.
        await using var other = NewDb(name);
        Assert.Null(await Service(other, provider, audit, Now).RenewForOperatorAsync(Guid.CreateVersion7(), subscription.Id, true, NoOp, default));
    }

    [Fact]
    public async Task A_cancelled_subscription_is_never_charged()
    {
        var name = NewName();
        var subscription = await StartAsync(name);
        var provider = new RecordingProvider();
        await using (var db = NewDb(name))
        {
            await Service(db, provider, new RecordingAudit(), Now).CancelAsync(Tenant, subscription.Id, default);
        }

        await using (var db = NewDb(name))
        {
            var result = await Service(db, provider, new RecordingAudit(), Now.AddMonths(2))
                .RenewForOperatorAsync(Tenant, subscription.Id, billEarly: true, NoOp, default);
            Assert.Equal(SubscriptionRenewOutcome.Cancelled, result!.Outcome);
        }

        await using (var db = NewDb(name))
        {
            // The Development renew used to charge the card first and only then refuse (money taken, nothing booked).
            var dev = await Service(db, provider, new RecordingAudit(), Now.AddMonths(2)).RenewAsync(Tenant, subscription.Id, default);
            Assert.Equal(SubscriptionStatus.Cancelled, dev!.Status);
        }

        Assert.Empty(provider.Requests);
        Assert.Empty(await NewDb(name).JournalEntries.ToListAsync());
    }

    [Fact]
    public async Task The_operators_audit_entry_commits_in_the_same_save_as_the_renewal_and_nothing_is_saved_after_it()
    {
        var name = NewName();
        var subscription = await StartAsync(name);
        var saves = new SaveRecorder();
        await using var db = new PaymentsDbContext(
            new DbContextOptionsBuilder<PaymentsDbContext>().UseInMemoryDatabase(name).AddInterceptors(saves).Options);
        int? savesBeforeAudit = null;

        var result = await Service(db, new RecordingProvider(), new RecordingAudit(), Now.AddMonths(1).AddHours(1)).RenewForOperatorAsync(
            Tenant, subscription.Id, billEarly: false,
            (s, _) =>
            {
                savesBeforeAudit = saves.Saves.Count;
                return Task.CompletedTask;
            },
            default);

        Assert.Equal(SubscriptionRenewOutcome.Charged, result!.Outcome);
        Assert.NotNull(savesBeforeAudit);
        // The save right after the audit is recorded is the one that commits the renewal (its history row + ledger entry)…
        var commit = saves.Saves[savesBeforeAudit!.Value];
        Assert.True(commit.RenewalAdded);
        Assert.True(commit.JournalEntryAdded);
        // …no earlier save committed it (the attempt and the pinned amount commit before the provider call, by design)…
        Assert.DoesNotContain(saves.Saves.Take(savesBeforeAudit.Value), s => s.RenewalAdded || s.JournalEntryAdded);
        // …and it is the last one: the audit never rides a second SaveChanges after the money.
        Assert.Equal(savesBeforeAudit.Value + 1, saves.Saves.Count);
    }

    // ---- F14: an earlier 3-D Secure intent ------------------------------------------------------------------------

    [Fact]
    public async Task A_new_attempt_first_cancels_the_earlier_3DS_intent_at_the_provider()
    {
        var name = NewName();
        var subscription = await StartAsync(name);
        var provider = new RecordingProvider { Outcome = PaymentOutcome.RequiresAction };
        var due = subscription.CurrentPeriodEnd.AddHours(1);
        await RenewAsOperatorAsync(name, provider, due);                     // attempt 0 waits for 3-D Secure
        var first = await NewDb(name).SubscriptionChargeAttempts.AsNoTracking().SingleAsync();

        provider.Outcome = PaymentOutcome.Succeeded;
        await RenewAsOperatorAsync(name, provider, due.AddHours(1));          // attempt 1

        Assert.Equal((first.PaymentIntentId!, $"void-{first.IdempotencyKey}"), Assert.Single(provider.Cancels));
        await using var fresh = NewDb(name);
        Assert.Equal(nameof(PaymentOutcome.Cancelled), (await fresh.SubscriptionChargeAttempts.SingleAsync(a => a.Id == first.Id)).Outcome);
        Assert.Equal(2, provider.Requests.Count);
        Assert.Single(await fresh.JournalEntries.ToListAsync());             // the period is booked once
        Assert.Equal(SubscriptionStatus.Active, (await fresh.Subscriptions.SingleAsync()).Status);
    }

    [Fact]
    public async Task An_earlier_intent_that_already_succeeded_settles_the_period_and_nothing_is_charged_again()
    {
        var name = NewName();
        var subscription = await StartAsync(name);
        var provider = new RecordingProvider { Outcome = PaymentOutcome.RequiresAction };
        var due = subscription.CurrentPeriodEnd.AddHours(1);
        await RenewAsOperatorAsync(name, provider, due);
        var first = await NewDb(name).SubscriptionChargeAttempts.AsNoTracking().SingleAsync();

        provider.CancelOutcome = PaymentCancelOutcome.AlreadySucceeded;     // the customer completed 3-D Secure meanwhile
        provider.Outcome = PaymentOutcome.Succeeded;
        await RenewAsOperatorAsync(name, provider, due.AddHours(1));

        Assert.Single(provider.Requests);                                    // no second charge
        await using (var fresh = NewDb(name))
        {
            Assert.NotNull((await fresh.SubscriptionChargeAttempts.SingleAsync(a => a.Id == first.Id)).SettledAt);
            Assert.Single(await fresh.SubscriptionChargeAttempts.ToListAsync());
            Assert.Equal(subscription.CurrentPeriodEnd.AddMonths(1), (await fresh.Subscriptions.SingleAsync()).CurrentPeriodEnd);
            Assert.Equal(first.PaymentIntentId, (await fresh.Payments.SingleAsync()).PaymentIntentId);
        }

        // The success event that follows finds the period settled by that attempt: nothing more is booked.
        await using (var webhookDb = NewDb(name))
        {
            Assert.True(await Service(webhookDb, provider, new RecordingAudit(), due.AddHours(2)).SettleAttemptAsync(first.PaymentIntentId!, default));
            await webhookDb.SaveChangesAsync();
        }

        Assert.Single(await NewDb(name).JournalEntries.ToListAsync());
    }

    [Fact]
    public async Task An_earlier_intent_still_processing_blocks_a_new_charge()
    {
        var name = NewName();
        var subscription = await StartAsync(name);
        var provider = new RecordingProvider { Outcome = PaymentOutcome.RequiresAction };
        var due = subscription.CurrentPeriodEnd.AddHours(1);
        await RenewAsOperatorAsync(name, provider, due);

        provider.CancelOutcome = PaymentCancelOutcome.NotCancellable;
        provider.Outcome = PaymentOutcome.Succeeded;
        await RenewAsOperatorAsync(name, provider, due.AddHours(1));

        Assert.Single(provider.Requests);                                    // never a second charge on top of one in flight
        var stored = await NewDb(name).Subscriptions.AsNoTracking().SingleAsync();
        Assert.Equal((SubscriptionStatus.PastDue, SubscriptionChargeOutcomes.Error), (stored.Status, stored.LastFailureReason));
    }

    // ---- F14: a success for a closed period -----------------------------------------------------------------------

    [Fact]
    public async Task A_success_for_a_closed_period_is_booked_then_refunded_once_and_the_subscription_keeps_renewing()
    {
        await using var flow = await Flow.StartAsync();
        var subscription = await flow.AddSubscriptionAsync();
        // An attempt for the PREVIOUS period, still waiting for 3-D Secure; that period was paid by another attempt.
        var attempt = await flow.AddAttemptAsync(subscription, subscription.CurrentPeriodStart, "pi_closed_1", 1_000);

        var published = await flow.WebhookAsync(Succeeded("evt_closed_1", "pi_closed_1", 1_000));
        var reference = SubscriptionService.ClosedPeriodChargeReference(subscription.Id, attempt.Id);
        var request = Assert.Single(published.OfType<RefundRequested>());
        await using (var db = flow.Db())
        {
            var payment = await db.Payments.SingleAsync(p => p.ChargeReference == reference);
            Assert.Equal((PaymentKind.Renewal, PaymentStatus.Succeeded, 1_000L, "pi_closed_1"), (payment.Kind, payment.Status, payment.AmountMinor, payment.PaymentIntentId));
            Assert.Equal(
                (CancelledOrderPayments.RefundIdFor(payment.Id), reference, 1_000L, RefundKind.Cancellation, CancelledOrderPayments.RequestedBy, (Guid?)Tenant),
                (request.RefundId, request.ChargeReference, request.AmountMinor, request.Kind, request.RequestedBy, request.TenantId));
            var audit = Assert.Single(flow.Audit.Drafts);
            Assert.Equal((CancelledOrderPayments.AuditAction, payment.Id.ToString(), Tenant), (audit.Action, audit.ResourceId, audit.TenantId));
        }

        Assert.DoesNotContain(published, m => m is SubscriptionRenewalSettled); // the period is not settled again

        await flow.ExecuteAsync(request);
        Assert.Equal(("pi_closed_1", 1_000L, request.RefundId.ToString()), Assert.Single(flow.Rail.Refunds));
        await using (var db = flow.Db())
        {
            Assert.Equal(PaymentStatus.Refunded, (await db.Payments.SingleAsync(p => p.ChargeReference == reference)).Status);
            await AssertBalancedAsync(db, 2);
            // The refund of a closed-period charge ends nothing: the subscription keeps renewing.
            Assert.Equal(SubscriptionStatus.Active, (await db.Subscriptions.SingleAsync()).Status);
        }

        Assert.Empty((await flow.Harness.Published.SelectAsync<EntitlementsRevoked>().ToListAsync()));

        // A redelivery (another event id) and the same refund again book and refund nothing more.
        Assert.Empty((await flow.WebhookAsync(Succeeded("evt_closed_1_bis", "pi_closed_1", 1_000))).OfType<RefundRequested>());
        await flow.ExecuteAsync(request);
        Assert.Single(flow.Rail.Refunds);
        await AssertBalancedAsync(flow.Db(), 2);
    }

    [Fact]
    public async Task A_success_for_a_cancelled_subscription_is_booked_then_refunded()
    {
        await using var flow = await Flow.StartAsync();
        var subscription = await flow.AddSubscriptionAsync(SubscriptionStatus.Cancelled);
        await flow.AddAttemptAsync(subscription, subscription.CurrentPeriodEnd, "pi_cancelled_1", 1_000);

        var request = Assert.Single((await flow.WebhookAsync(Succeeded("evt_cancelled_1", "pi_cancelled_1", 1_000))).OfType<RefundRequested>());
        await flow.ExecuteAsync(request);

        Assert.Single(flow.Rail.Refunds);
        await AssertBalancedAsync(flow.Db(), 2);
        Assert.Empty(await flow.Db().SubscriptionRenewals.Where(r => r.Sequence > 1).ToListAsync());
    }

    // ---- F21: a full refund / lost chargeback ends the subscription ------------------------------------------------

    [Fact]
    public async Task A_full_refund_of_a_recurring_order_cancels_its_subscriptions_voids_open_intents_and_revokes_its_access()
    {
        await using var flow = await Flow.StartAsync();
        var payment = await flow.AddOrderPaymentAsync("pi_order_1", 5_000);
        var monthly = await flow.AddSubscriptionAsync(orderId: payment.OrderId);
        var yearly = await flow.AddSubscriptionAsync(orderId: payment.OrderId);
        var unrelated = await flow.AddSubscriptionAsync();
        await flow.AddAttemptAsync(yearly, yearly.CurrentPeriodEnd, "pi_open_3ds", 1_000);

        await flow.ExecuteAsync(Refund(payment, 5_000));
        await flow.WaitForReversalsAsync();

        await using var db = flow.Db();
        Assert.Equal(SubscriptionStatus.Cancelled, (await db.Subscriptions.SingleAsync(s => s.Id == monthly.Id)).Status);
        Assert.Equal(SubscriptionStatus.Cancelled, (await db.Subscriptions.SingleAsync(s => s.Id == yearly.Id)).Status);
        Assert.Equal(SubscriptionStatus.Active, (await db.Subscriptions.SingleAsync(s => s.Id == unrelated.Id)).Status);
        Assert.Equal("pi_open_3ds", Assert.Single(flow.Rail.Cancels).Intent); // no longer payable
        var revoked = Assert.Single((await flow.Harness.Published.SelectAsync<EntitlementsRevoked>().ToListAsync())).Context.Message;
        Assert.Equal((Tenant, payment.OrderId, PaymentsSubscriptionReversalConsumer.Refunded), (revoked.TenantId, revoked.OrderId, revoked.Reason));
        Assert.Null(revoked.Lines);                                           // the whole order's access
        Assert.Equal(2, flow.Audit.Drafts.Count(d => d.Action == PaymentsSubscriptionReversalConsumer.AuditAction));
    }

    [Fact]
    public async Task A_partial_refund_of_a_recurring_order_changes_nothing()
    {
        await using var flow = await Flow.StartAsync();
        var payment = await flow.AddOrderPaymentAsync("pi_order_2", 5_000);
        var subscription = await flow.AddSubscriptionAsync(orderId: payment.OrderId);

        await flow.ExecuteAsync(Refund(payment, 2_000));
        await flow.WaitForReversalsAsync();

        Assert.Equal(SubscriptionStatus.Active, (await flow.Db().Subscriptions.SingleAsync(s => s.Id == subscription.Id)).Status);
        Assert.Empty((await flow.Harness.Published.SelectAsync<EntitlementsRevoked>().ToListAsync()));
        Assert.DoesNotContain(flow.Audit.Drafts, d => d.Action == PaymentsSubscriptionReversalConsumer.AuditAction);
    }

    [Fact]
    public async Task A_lost_chargeback_of_a_renewal_cancels_that_subscription_and_revokes_only_its_line_once()
    {
        await using var flow = await Flow.StartAsync();
        var subscription = await flow.AddSubscriptionAsync();
        var sibling = await flow.AddSubscriptionAsync(orderId: subscription.OrderId);
        var renewal = await flow.AddRenewalPaymentAsync(subscription, "pi_renewal_1", 1_000);

        var chargeback = new PaymentChargedBack(subscription.OrderId, "pi_renewal_1", 1_000, renewal.ChargeReference);
        await flow.PublishAsync(chargeback);
        await flow.PublishAsync(chargeback, expectedConsumed: 2);             // a redelivery

        await using var db = flow.Db();
        Assert.Equal(SubscriptionStatus.Cancelled, (await db.Subscriptions.SingleAsync(s => s.Id == subscription.Id)).Status);
        Assert.Equal(SubscriptionStatus.Active, (await db.Subscriptions.SingleAsync(s => s.Id == sibling.Id)).Status);
        var revoked = (await flow.Harness.Published.SelectAsync<EntitlementsRevoked>().ToListAsync()).Select(m => m.Context.Message).First();
        Assert.Equal(PaymentsSubscriptionReversalConsumer.ChargedBack, revoked.Reason);
        Assert.Equal(new RevokedEntitlementLine(subscription.ProductId, subscription.VariantId), Assert.Single(revoked.Lines!));
        Assert.Single(flow.Audit.Drafts, d => d.Action == PaymentsSubscriptionReversalConsumer.AuditAction); // audited once
    }

    // ---- Helpers --------------------------------------------------------------------------------------------------

    private static Task NoOp(Subscription subscription, CancellationToken ct) => Task.CompletedTask;

    private static string NewName() => $"e3_{Guid.NewGuid():N}";

    private static PaymentsDbContext NewDb(string name) =>
        new(new DbContextOptionsBuilder<PaymentsDbContext>().UseInMemoryDatabase(name).Options);

    private static SubscriptionService Service(PaymentsDbContext db, RecordingProvider provider, RecordingAudit audit, DateTimeOffset at) =>
        new(db, new SingleProviderRegistry(provider),
            new PaymentModeResolver(PaymentTestSupport.Config(("Payments:Mode", "Sandbox")), PaymentTestSupport.Env(Environments.Development)),
            new FixedTime(at), new ListLogger<SubscriptionService>(), new RecordingPublisher(), audit);

    private static async Task<Subscription> StartAsync(string name)
    {
        await using var db = NewDb(name);
        var subscription = Subscription.Start(
            Tenant, Guid.CreateVersion7(), "renewal@example.com", Guid.CreateVersion7(), null, BillingPeriod.Monthly, 1_000, "USD", Now,
            "cus_1", "pm_1");
        db.Subscriptions.Add(subscription);
        await db.SaveChangesAsync();
        return subscription;
    }

    private static async Task RenewAsOperatorAsync(string name, RecordingProvider provider, DateTimeOffset at)
    {
        await using var db = NewDb(name);
        var subscription = await db.Subscriptions.AsNoTracking().SingleAsync();
        await Service(db, provider, new RecordingAudit(), at).RenewForOperatorAsync(Tenant, subscription.Id, billEarly: false, NoOp, default);
    }

    private static PaymentWebhookEvent Succeeded(string eventId, string intentId, long amount) =>
        new(eventId, PaymentWebhookKind.PaymentSucceeded, intentId, amount, 0, null);

    private static RefundRequested Refund(Payment payment, long amount) =>
        new(Guid.CreateVersion7(), payment.OrderId, amount, "E3 test refund", "admin", Kind: RefundKind.PriceReduction, TenantId: payment.TenantId);

    private static async Task AssertBalancedAsync(PaymentsDbContext db, int expectedEntries)
    {
        var entries = await db.JournalEntries.Include(e => e.Lines).ToListAsync();
        Assert.Equal(expectedEntries, entries.Count);
        Assert.All(entries, e => Assert.Equal(e.Lines.Sum(l => l.DebitMinor), e.Lines.Sum(l => l.CreditMinor)));
        // Sale + full refund: cash is back where it started.
        Assert.Equal(0, entries.SelectMany(e => e.Lines).Where(l => l.AccountCode.StartsWith("cash.", StringComparison.Ordinal)).Sum(l => l.DebitMinor - l.CreditMinor));
    }

    /// <summary>Records each SaveChanges: whether it added a renewal history row / a journal entry.</summary>
    private sealed class SaveRecorder : SaveChangesInterceptor
    {
        public List<(bool RenewalAdded, bool JournalEntryAdded)> Saves { get; } = [];

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var tracker = eventData.Context!.ChangeTracker;
            Saves.Add((
                tracker.Entries<SubscriptionRenewal>().Any(e => e.State == EntityState.Added),
                tracker.Entries<Domain.Ledger.JournalEntry>().Any(e => e.State == EntityState.Added)));
            return base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

    /// <summary>
    /// The real consumers (<see cref="ExecuteRefundConsumer"/>, <see cref="PaymentsSubscriptionReversalConsumer"/>) on the
    /// in-memory test harness, the real <see cref="PaymentEventProcessor"/>, one in-memory database and a recording provider.
    /// </summary>
    private sealed class Flow : IAsyncDisposable
    {
        private readonly string _name = Guid.NewGuid().ToString();
        private ServiceProvider _services = null!;

        public RecordingProvider Rail { get; } = new() { ProviderKey = "stripe" };
        public RecordingAudit Audit { get; } = new();
        public ITestHarness Harness { get; private set; } = null!;

        public static async Task<Flow> StartAsync()
        {
            var flow = new Flow();
            IConfiguration config = PaymentTestSupport.Config(("Payments:Mode", "Sandbox"));
            var modes = new PaymentModeResolver(config, PaymentTestSupport.Env(Environments.Development));
            flow._services = new ServiceCollection()
                .AddDbContext<PaymentsDbContext>(o => o.UseInMemoryDatabase(flow._name))
                .AddSingleton(config)
                .AddSingleton(modes)
                .AddSingleton<IPaymentProviderRegistry>(new PaymentProviderRegistry([flow.Rail], modes))
                .AddSingleton<IAuditRecorder>(flow.Audit)
                .AddScoped<SubscriptionService>()
                .AddSingleton(TimeProvider.System)
                .AddLogging()
                .AddMassTransitTestHarness(x =>
                {
                    x.AddConsumer<ExecuteRefundConsumer>();
                    x.AddConsumer<PaymentsSubscriptionReversalConsumer>();
                })
                .BuildServiceProvider(true);
            flow.Harness = flow._services.GetRequiredService<ITestHarness>();
            await flow.Harness.Start();
            return flow;
        }

        public PaymentsDbContext Db() => new(new DbContextOptionsBuilder<PaymentsDbContext>().UseInMemoryDatabase(_name).Options);

        public async Task<Subscription> AddSubscriptionAsync(SubscriptionStatus status = SubscriptionStatus.Active, Guid? orderId = null)
        {
            var subscription = Subscription.Start(
                Tenant, orderId ?? Guid.CreateVersion7(), "buyer@example.com", Guid.CreateVersion7(), Guid.CreateVersion7(),
                BillingPeriod.Monthly, 1_000, "USD", Now, "cus_1", "pm_1");
            if (status == SubscriptionStatus.Cancelled)
            {
                subscription.Cancel(Now);
            }

            await using var db = Db();
            db.Subscriptions.Add(subscription);
            await db.SaveChangesAsync();
            return subscription;
        }

        public async Task<SubscriptionChargeAttempt> AddAttemptAsync(Subscription subscription, DateTimeOffset periodEnd, string intentId, long amount)
        {
            var attempt = new SubscriptionChargeAttempt
            {
                Id = Guid.CreateVersion7(),
                TenantId = Tenant,
                SubscriptionId = subscription.Id,
                PeriodEnd = periodEnd,
                Attempt = 0,
                IdempotencyKey = $"{subscription.PeriodKeyFor(periodEnd)}-a0",
                Trigger = SubscriptionChargeTrigger.Renewal,
                AmountMinor = amount,
                Currency = "USD",
                PaymentIntentId = intentId,
                Outcome = nameof(PaymentOutcome.RequiresAction),
                CreatedAt = Now,
            };
            await using var db = Db();
            db.SubscriptionChargeAttempts.Add(attempt);
            await db.SaveChangesAsync();
            return attempt;
        }

        public async Task<Payment> AddOrderPaymentAsync(string intentId, long amount)
        {
            var orderId = Guid.CreateVersion7();
            var sale = Domain.Ledger.Ledger.Sale(
                orderId, amount, 0, 0, "USD", Now, PaymentMethodKind.Card, "stripe", null, null, null, 0, null, null);
            var payment = new Payment
            {
                Id = Guid.CreateVersion7(),
                TenantId = Tenant,
                OrderId = orderId,
                PaymentIntentId = intentId,
                AmountMinor = amount,
                Currency = "USD",
                Status = PaymentStatus.Succeeded,
                Provider = "stripe",
                CreatedAt = Now,
            };
            await using var db = Db();
            db.JournalEntries.Add(sale);
            db.Payments.Add(payment);
            await db.SaveChangesAsync();
            return payment;
        }

        public async Task<Payment> AddRenewalPaymentAsync(Subscription subscription, string intentId, long amount)
        {
            var sale = Domain.Ledger.Ledger.Sale(
                subscription.OrderId, amount, 0, 0, "USD", Now, PaymentMethodKind.Card, "stripe", null, null, null, 0, null, null,
                $"renew-{subscription.Id}-2", "renewal");
            var payment = Payment.ForSettledCharge(
                PaymentKind.Renewal, Tenant, sale, null, subscription.OrderId, subscription.Id, intentId, amount, "USD", "stripe", null,
                "cus_1", "pm_1", Now);
            await using var db = Db();
            db.JournalEntries.Add(sale);
            db.Payments.Add(payment);
            await db.SaveChangesAsync();
            return payment;
        }

        /// <summary>Runs one provider event through the real processor; returns what it published.</summary>
        public async Task<List<object>> WebhookAsync(PaymentWebhookEvent ev)
        {
            await using var scope = _services.CreateAsyncScope();
            await using var db = Db();
            var publisher = new RecordingPublisher();
            var modes = scope.ServiceProvider.GetRequiredService<PaymentModeResolver>();
            var processor = new PaymentEventProcessor(
                db, publisher, new NoDedupe(), TimeProvider.System, new ListLogger<PaymentEventProcessor>(),
                new SubscriptionService(db, new SingleProviderRegistry(Rail), modes, TimeProvider.System, new ListLogger<SubscriptionService>(), publisher, Audit),
                UsageBilling.For(db, Rail, TimeProvider.System, publisher),
                new CancelledOrderPayments(db, publisher, Audit, new ListLogger<CancelledOrderPayments>()));
            await processor.ProcessAsync(ev, default);
            return publisher.Published.Where(m => m is not AuditEntryRecorded).ToList();
        }

        /// <summary>Executes a refund request through the real refund consumer (and whatever its completion triggers).</summary>
        public async Task ExecuteAsync(RefundRequested request)
        {
            await Harness.Bus.Publish(request);
            await WaitUntilAsync(async () => (await Harness.Consumed.Any<RefundRequested>(m => m.Context.Message.RefundId == request.RefundId)));
            Assert.All((await Harness.Consumed.SelectAsync<RefundRequested>().ToListAsync()), m => Assert.Null(m.Exception));
        }

        public async Task PublishAsync(PaymentChargedBack message, int expectedConsumed = 1)
        {
            await Harness.Bus.Publish(message);
            await WaitUntilAsync(async () => (await Harness.Consumed.SelectAsync<PaymentChargedBack>().Count()) >= expectedConsumed);
            Assert.All((await Harness.Consumed.SelectAsync<PaymentChargedBack>().ToListAsync()), m => Assert.Null(m.Exception));
        }

        /// <summary>Waits until every RefundCompleted published so far has been consumed by the reversal consumer.</summary>
        public async Task WaitForReversalsAsync()
        {
            await WaitUntilAsync(async () => (await Harness.Published.Any<RefundCompleted>()));
            var completed = (await Harness.Published.SelectAsync<RefundCompleted>().Count());
            await WaitUntilAsync(async () => (await Harness.Consumed.SelectAsync<RefundCompleted>().Count()) >= completed);
            Assert.All((await Harness.Consumed.SelectAsync<RefundCompleted>().ToListAsync()), m => Assert.Null(m.Exception));
        }

        // The condition reads the harness through its ASYNC lists (audit E18): the synchronous Consumed/Published.Select<T>()
        // deadlocked when the harness's inactivity cancel fired while it was enumerating (it holds the list's lock while
        // waiting for that cancel callback, which itself waits for the lock) — a unit-lane run hung for 20 minutes.
        private static async Task WaitUntilAsync(Func<Task<bool>> condition)
        {
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (!await condition())
            {
                Assert.True(DateTime.UtcNow < deadline, "timed out waiting for the harness");
                await Task.Delay(20);
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Harness.Stop();
            await _services.DisposeAsync();
        }
    }
}
