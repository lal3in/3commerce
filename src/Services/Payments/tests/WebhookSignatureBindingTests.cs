using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Infrastructure;
using ThreeCommerce.Payments.Infrastructure.Providers;

namespace ThreeCommerce.Payments.Tests;

/// <summary>
/// Audit D2 (money F18, ADR-0092): a valid webhook signature changes a payment only when one of the secrets that signed it
/// belongs to the account that settled that payment. A secret of another tenant's account verifies the signature but books
/// nothing; a platform secret applies an account's payment only while that account has no secret of its own; the platform's
/// own payments (renewals, usage charges, host-default checkouts) and legacy rows take a platform secret or one of their
/// tenant's accounts' secrets; an unknown intent is only deferred, never applied.
/// </summary>
public class WebhookSignatureBindingTests
{
    private static readonly Guid TenantA = Guid.CreateVersion7();
    private static readonly Guid TenantB = Guid.CreateVersion7();
    private static readonly Guid AccountA = Guid.CreateVersion7();
    private static readonly Guid AccountA2 = Guid.CreateVersion7();
    private static readonly Guid AccountB = Guid.CreateVersion7();

    private static readonly WebhookSecretCandidate SecretA = new(Guid.CreateVersion7(), AccountA, TenantA, "whsec_a");
    private static readonly WebhookSecretCandidate SecretARotated = new(Guid.CreateVersion7(), AccountA, TenantA, "whsec_a_new");
    private static readonly WebhookSecretCandidate SecretB = new(Guid.CreateVersion7(), AccountB, TenantB, "whsec_b");
    private static readonly WebhookSecretCandidate Platform = new(Guid.CreateVersion7(), null, null, "whsec_platform");
    private static readonly WebhookSecretCandidate ConfigFallback = new(null, null, null, "whsec_config");

    private static readonly WebhookSecretCandidate[] AllActive = [SecretARotated, SecretA, SecretB, Platform];

    private static WebhookSignature SignedBy(params WebhookSecretCandidate[] signers) => WebhookSignature.From(signers, AllActive);

    // ---------------------------------------------------------------- the rule

    [Fact]
    public void An_account_payment_takes_only_its_own_accounts_secrets_old_or_new()
    {
        var owner = new WebhookOwner(TenantA, AccountA);
        Assert.True(SignedBy(SecretA).Admits(owner));
        Assert.True(SignedBy(SecretARotated).Admits(owner)); // rotation: both active secrets apply
        Assert.False(SignedBy(SecretB).Admits(owner));       // another tenant's account: the F18 forgery
        Assert.False(SignedBy(Platform).Admits(owner));      // the account has secrets of its own
        Assert.True(SignedBy(SecretB, SecretA).Admits(owner)); // one of several signers suffices
    }

    [Fact]
    public void A_platform_secret_applies_an_accounts_payment_only_while_that_account_has_none_of_its_own()
    {
        var owner = new WebhookOwner(TenantA, AccountA2); // no active secret of its own
        Assert.True(SignedBy(Platform).Admits(owner));
        Assert.True(WebhookSignature.From([ConfigFallback], [SecretB, ConfigFallback]).Admits(owner));
        Assert.False(SignedBy(SecretA).Admits(owner)); // a sibling account's secret is still not this account's
        Assert.False(SignedBy(SecretB).Admits(owner));
    }

    [Fact]
    public void A_platform_settled_or_legacy_payment_takes_a_platform_secret_or_one_of_its_tenants_accounts()
    {
        var owner = new WebhookOwner(TenantA, null);
        Assert.True(SignedBy(Platform).Admits(owner));
        Assert.True(SignedBy(SecretA).Admits(owner));
        Assert.False(SignedBy(SecretB).Admits(owner));
        Assert.True(WebhookSignature.Internal.Admits(owner));
        Assert.False(SignedBy().Admits(owner));
    }

    // ---------------------------------------------------------------- the processor

    [Fact]
    public async Task Another_tenants_account_secret_books_nothing_and_records_nothing_then_the_owner_secret_books_it()
    {
        var (db, publisher) = Setup();
        var orderId = Guid.CreateVersion7();
        db.Payments.Add(OrderPayment(orderId, "pi_a_1", TenantA, AccountA));
        await db.SaveChangesAsync();
        var ev = Succeeded("evt_bind_1", "pi_a_1");

        Assert.Equal(WebhookOutcome.SignerRefused, await Processor(db, publisher).ProcessAsync(ev, SignedBy(SecretB), default));

        db.ChangeTracker.Clear();
        Assert.Equal(PaymentStatus.Pending, (await db.Payments.SingleAsync(p => p.OrderId == orderId)).Status);
        Assert.False(await db.JournalEntries.AnyAsync(e => e.Reference == orderId.ToString()));
        Assert.False(await db.WebhookInbox.AnyAsync(x => x.EventId == "evt_bind_1")); // the owner's delivery still applies it
        Assert.Empty(publisher.Published);

        Assert.Equal(WebhookOutcome.Processed, await Processor(db, publisher).ProcessAsync(ev, SignedBy(SecretA), default));
        Assert.Equal(PaymentStatus.Succeeded, (await db.Payments.SingleAsync(p => p.OrderId == orderId)).Status);
        Assert.Equal(1, await db.JournalEntries.CountAsync(e => e.Reference == orderId.ToString()));
        Assert.Single(publisher.Published.OfType<PaymentSucceeded>());
    }

    [Fact]
    public async Task A_forged_event_naming_another_tenants_order_does_not_attach_its_intent()
    {
        var (db, publisher) = Setup();
        var orderId = Guid.CreateVersion7();
        db.Payments.Add(OrderPayment(orderId, intentId: string.Empty, TenantA, AccountA)); // waiting for its intent (ADR-0075)
        await db.SaveChangesAsync();

        var outcome = await Processor(db, publisher).ProcessAsync(Succeeded("evt_bind_2", "pi_forged", orderId), SignedBy(SecretB), default);

        Assert.Equal(WebhookOutcome.SignerRefused, outcome);
        db.ChangeTracker.Clear();
        var payment = await db.Payments.SingleAsync(p => p.OrderId == orderId);
        Assert.Equal((string.Empty, PaymentStatus.Pending), (payment.PaymentIntentId, payment.Status));
        Assert.False(await db.WebhookInbox.AnyAsync());
        Assert.Empty(publisher.Published);
    }

    [Fact]
    public async Task A_dispute_signed_by_another_tenants_account_reverses_nothing()
    {
        var (db, publisher) = Setup();
        var orderId = Guid.CreateVersion7();
        var payment = OrderPayment(orderId, "pi_a_3", TenantA, AccountA);
        payment.Status = PaymentStatus.Succeeded;
        db.Payments.Add(payment);
        await db.SaveChangesAsync();

        var dispute = new PaymentWebhookEvent("evt_bind_3", PaymentWebhookKind.DisputeFundsWithdrawn, "pi_a_3", 5_000, 1_500, null, "dp_1", "needs_response");
        Assert.Equal(WebhookOutcome.SignerRefused, await Processor(db, publisher).ProcessAsync(dispute, SignedBy(SecretB), default));

        db.ChangeTracker.Clear();
        Assert.Equal(DisputeStatus.None, (await db.Payments.SingleAsync(p => p.OrderId == orderId)).DisputeStatus);
        Assert.False(await db.JournalEntries.AnyAsync());
        Assert.Empty(publisher.Published);
    }

    [Fact]
    public async Task A_renewal_attempt_takes_a_platform_secret_but_not_another_tenants_account_secret()
    {
        var (db, publisher) = Setup();
        db.SubscriptionChargeAttempts.Add(new SubscriptionChargeAttempt
        {
            Id = Guid.CreateVersion7(),
            TenantId = TenantA,
            SubscriptionId = Guid.CreateVersion7(),
            Attempt = 1,
            IdempotencyKey = "renew-bind-1",
            AmountMinor = 1_000,
            Currency = "EUR",
            PaymentIntentId = "pi_renew_bind",
            Outcome = "Failed",
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        var failed = new PaymentWebhookEvent("evt_bind_4", PaymentWebhookKind.PaymentFailed, "pi_renew_bind", 1_000, 0, "declined");

        Assert.Equal(WebhookOutcome.SignerRefused, await Processor(db, publisher).ProcessAsync(failed, SignedBy(SecretB), default));
        db.ChangeTracker.Clear();
        Assert.False(await db.WebhookInbox.AnyAsync());

        Assert.Equal(WebhookOutcome.Processed, await Processor(db, publisher).ProcessAsync(failed, SignedBy(Platform), default));
        Assert.True(await db.WebhookInbox.AnyAsync(x => x.EventId == "evt_bind_4"));
    }

    [Fact]
    public async Task An_unknown_intent_is_only_deferred_whoever_signed_it()
    {
        var (db, publisher) = Setup();

        var outcome = await Processor(db, publisher).ProcessAsync(Succeeded("evt_bind_5", "pi_nobody"), SignedBy(SecretB), default);

        Assert.Equal(WebhookOutcome.Deferred, outcome);
        Assert.False(await db.WebhookInbox.AnyAsync());
        Assert.False(await db.JournalEntries.AnyAsync());
        Assert.Empty(publisher.Published);
    }

    // ---------------------------------------------------------------- helpers

    private static (PaymentsDbContext Db, RecordingPublisher Publisher) Setup() =>
        (new PaymentsDbContext(new DbContextOptionsBuilder<PaymentsDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options),
            new RecordingPublisher());

    private static PaymentEventProcessor Processor(PaymentsDbContext db, RecordingPublisher publisher)
    {
        var rail = new RecordingProvider();
        var clock = TimeProvider.System;
        var modes = new PaymentModeResolver(PaymentTestSupport.Config(("Payments:Mode", "Sandbox")), PaymentTestSupport.Env(Environments.Development));
        return new PaymentEventProcessor(
            db, publisher, new NoDedupe(), clock, new ListLogger<PaymentEventProcessor>(),
            new SubscriptionService(db, new SingleProviderRegistry(rail), modes, clock, new ListLogger<SubscriptionService>(), publisher, new RecordingAudit()),
            UsageBilling.For(db, rail, clock, publisher),
            CancelledOrders.For(db, publisher),
            PaymentTestSupport.Config());
    }

    private static PaymentWebhookEvent Succeeded(string eventId, string intentId, Guid? orderId = null) =>
        new(eventId, PaymentWebhookKind.PaymentSucceeded, intentId, 5_000, 0, null, OrderId: orderId);

    private static Payment OrderPayment(Guid orderId, string intentId, Guid tenantId, Guid? accountId) => new()
    {
        Id = Guid.CreateVersion7(),
        TenantId = tenantId,
        OrderId = orderId,
        PaymentIntentId = intentId,
        PaymentAccountId = accountId,
        AmountMinor = 5_000,
        Currency = "EUR",
        Status = PaymentStatus.Pending,
        CreatedAt = DateTimeOffset.UtcNow,
    };
}
