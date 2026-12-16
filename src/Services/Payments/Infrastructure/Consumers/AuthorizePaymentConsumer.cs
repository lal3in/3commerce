using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Domain.Ledger;
using ThreeCommerce.Payments.Infrastructure.Providers;

namespace ThreeCommerce.Payments.Infrastructure.Consumers;

/// <summary>
/// Request/response: creates the payment intent for the order gross, persists a pending Payment,
/// and returns the client secret. Idempotent on OrderId so a retried request reuses the
/// existing intent rather than creating a second. Tax is owned by Ordering (storefront-configured,
/// projected via StorefrontConfigChanged) and is already inside NetMinor — Payments charges it
/// verbatim and must never apply a second tax on top.
/// <para>
/// Everything tenant-owned it reads — the storefront's settling payment account and the member's vault and card — is
/// read in the ORDER's tenant (<see cref="AuthorizePayment.TenantId"/>, <see cref="CheckoutSettlement.TenantOf"/>), never
/// the host's configured default tenant (ADR-0039 amendment 2026-11-26).
/// </para>
/// <para>
/// <b>The Payment row exists before money can move (ADR-0075).</b> A saved card is charged synchronously by the provider
/// call, and the provider's success webhook can arrive before that call even returns. So the Payment (Pending, intent id
/// still empty) is committed in its OWN transaction BEFORE the provider is called, and the intent id is written in another
/// one right after it answers — neither waits for this consumer's outbox transaction, which commits only after
/// <see cref="Consume"/> returns. A webhook that still overtakes the intent id finds the payment through the order id the
/// provider echoes back (Stripe metadata), or is answered 409 and redelivered (<see cref="PaymentEventProcessor"/>). The
/// consumer's own context only READS the Payment: writing the row there too would wait on the very lock its outbox
/// transaction holds.
/// </para>
/// <para>
/// <b>A cancelled order is never charged (ADR-0076).</b> An authorization for an order Payments has recorded as cancelled
/// (an <c>AuthorizePayment</c> delayed past the payment window) faults with <see cref="OrderCancelledException"/> before
/// anything reaches the provider. If the cancellation lands while the provider call is in flight, the payment is already
/// Voided when the intent id is written, and the fresh intent is cancelled at once.
/// </para>
/// </summary>
public sealed class AuthorizePaymentConsumer(
    PaymentsDbContext db,
    IServiceScopeFactory scopes,
    IPaymentProviderRegistry registry,
    PaymentModeResolver modeResolver,
    IConfiguration configuration,
    TimeProvider time,
    ILogger<AuthorizePaymentConsumer> logger) : IConsumer<AuthorizePayment>
{
    public async Task Consume(ConsumeContext<AuthorizePayment> context)
    {
        var msg = context.Message;
        var ct = context.CancellationToken;
        if (await db.OrderCancellations.AnyAsync(c => c.OrderId == msg.OrderId, ct))
        {
            logger.LogWarning("AuthorizePayment for cancelled order {OrderId} refused; the provider is not asked", msg.OrderId);
            throw new OrderCancelledException(msg.OrderId);
        }

        var tenantId = CheckoutSettlement.TenantOf(msg, configuration, logger);
        // Map checkout's paymentOption → numeric PaymentMethodKind (ADR-0039), then route the method to
        // the PSP that settles it. Card/Apple Pay/Google Pay stay on the card PSP (the storefront's default
        // account); PayPal/Afterpay/Polar are standalone PSPs and settle on their own provider so the
        // ledger posts to cash.{provider}. Applies to a first authorization and a re-attaching retry alike, so a
        // shopper switching wallet on retry re-attributes correctly.
        var methodKind = PaymentMethodKindMapper.From(msg.PaymentOption);
        var (account, provider) = await CheckoutSettlement.ResolveAsync(
            db, registry, modeResolver, tenantId, methodKind, msg.StorefrontId, ct);
        var settlingProvider = LedgerProviders.Normalize(account.Provider);
        // The configured account that settles it — a webhook about the intent must be signed with one of ITS secrets (audit D2,
        // ADR-0092). The synthetic host default (no row, Guid.Empty) is the platform's own: null.
        Guid? settlingAccount = account.PaymentAccountId == Guid.Empty ? null : account.PaymentAccountId;

        var payment = await FindOrderPaymentAsync(msg.OrderId, ct);
        if (payment is null)
        {
            // PaymentCustomers and SavedPaymentMethods are under FORCE RLS (ADR-0024, owner decisions 2026-11-07 + 2026-11-15),
            // so the member's vault and card are read in the ORDER's tenant, carried on the message — never derived from the
            // tables themselves (a scope-less read of them returns nothing).
            var instrument = await CheckoutInstrument.FindAsync(db, tenantId, msg.UserId, msg.SavedPaymentMethodId, ct);
            var pending = new Payment
            {
                Id = Guid.CreateVersion7(),
                TenantId = tenantId, // the order's tenant: every admin read / refund of this payment is bound to it (ADR-0091)
                OrderId = msg.OrderId,
                StorefrontId = msg.StorefrontId, // per-storefront ledger attribution (phase 2)
                PaymentIntentId = string.Empty, // written once the provider answers (ADR-0075)
                AmountMinor = msg.NetMinor,
                TaxMinor = msg.TaxMinor, // tax portion of the charge → ledger books it as a tax liability (not revenue)
                ShippingMinor = msg.ShippingMinor, // shipping portion → ledger books it as its own income line
                // ADR-0063 § 16: the OSS part of the tax by destination → each posted to its own OSS liability account.
                OssTax = OssTaxSplit.Of(msg.OssTax?.Select(d => ((string?)d.Country, d.TaxMinor))).Within(msg.TaxMinor).Serialize(),
                Currency = msg.Currency,
                Status = PaymentStatus.Pending,
                // The shopper's chosen method and the settling PSP, both persisted so the ledger can
                // attribute the sale (cash.{provider}, "via {MethodKind}") instead of assuming Stripe.
                MethodKind = methodKind,
                Provider = settlingProvider,
                PaymentAccountId = settlingAccount,
                ProviderCustomerId = instrument.ProviderCustomerId,
                ProviderPaymentMethodId = instrument.ProviderPaymentMethodId,
                SavePaymentMethodRequested = msg.SavePaymentMethod,
                CreatedAt = time.GetUtcNow(),
            };

            // A concurrent authorization of the same order (a re-attaching retry overtaking the first) may have committed
            // its row first — then this one re-attaches to it like any retry.
            payment = await TryRecordPendingAsync(pending, ct)
                ? pending
                : await FindOrderPaymentAsync(msg.OrderId, ct)
                  ?? throw new InvalidOperationException($"Order {msg.OrderId}'s payment vanished after a conflicting insert.");
        }

        // A first authorization, or a retried checkout re-attaching to its order (ADR-0074): either way the PSP is asked with
        // EXACTLY the parameters persisted on the row under the order's idempotency key, so a repeat returns the same intent
        // instead of a second charge. Stripe refuses a reused key whose parameters differ, so SetupFutureUsage is the row's too.
        var intent = await provider.AuthorizeAsync(
            new PaymentRequest(
                payment.OrderId,
                payment.AmountMinor,
                payment.Currency,
                msg.IdempotencyKey,
                methodKind,
                account,
                payment.ProviderCustomerId,
                payment.ProviderPaymentMethodId,
                SetupFutureUsage: payment.SavePaymentMethodRequested && payment.ProviderCustomerId is not null),
            ct);

        var (intentId, status) = await RecordIntentAsync(payment.Id, intent.PaymentIntentId, methodKind, settlingProvider, settlingAccount, ct);
        if (status == PaymentStatus.Voided)
        {
            // The order was cancelled while the provider was being asked (ADR-0076): cancel the intent it just created. If it
            // was charged already (a saved card), its success webhook books the sale and refunds it.
            var cancelled = await provider.CancelAsync(intentId, PaymentsOrderCancelledConsumer.CancelKey(payment.OrderId), ct);
            logger.LogWarning(
                "Order {OrderId} was cancelled during its authorization; intent {Intent} cancel: {Outcome}", payment.OrderId, intentId, cancelled.Outcome);
            throw new OrderCancelledException(payment.OrderId);
        }

        await context.RespondAsync(new AuthorizePaymentResult(
            intentId, intent.ClientSecret ?? string.Empty, payment.AmountMinor, payment.TaxMinor));
    }

    /// <summary>
    /// The order's checkout Payment, read in a context of its own: the consumer's outbox transaction may hold a snapshot
    /// older than a row a concurrent authorization just committed.
    /// </summary>
    private async Task<Payment?> FindOrderPaymentAsync(Guid orderId, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var own = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await own.Payments.AsNoTracking().SingleOrDefaultAsync(p => p.OrderId == orderId && p.Kind == PaymentKind.Order, ct);
    }

    /// <summary>
    /// Commits the pending Payment in its own transaction, before any provider call (ADR-0075). False when the order already
    /// has one — the unique (OrderId, Kind = Order) index refused a concurrent second insert.
    /// </summary>
    private async Task<bool> TryRecordPendingAsync(Payment pending, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var own = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        own.Payments.Add(pending);
        try
        {
            await own.SaveChangesAsync(ct);
            return true;
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            logger.LogInformation("Order {OrderId} already has its payment (a concurrent authorization); re-attaching", pending.OrderId);
            return false;
        }
    }

    /// <summary>
    /// Writes the provider's intent id onto the payment in its own transaction — only into an EMPTY one (a webhook carrying
    /// the order id may already have attached it, ADR-0075) — and keeps the persisted method and settling PSP in step with
    /// this request (a retry may switch wallet). Returns the intent id the payment carries and its status (Voided when its
    /// order was cancelled meanwhile, ADR-0076).
    /// </summary>
    private async Task<(string IntentId, PaymentStatus Status)> RecordIntentAsync(
        Guid paymentId, string intentId, PaymentMethodKind methodKind, string settlingProvider, Guid? settlingAccount, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var own = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var payment = await own.Payments.SingleAsync(p => p.Id == paymentId, ct);
        if (payment.PaymentIntentId.Length == 0)
        {
            payment.PaymentIntentId = intentId;
        }
        else if (payment.PaymentIntentId != intentId)
        {
            // The same idempotency key should always return the same intent; a different one means the provider forgot the
            // key (Stripe keeps it 24 h). Keep the recorded intent — the other one's events park as unmatched and alert.
            logger.LogError(
                "Order {OrderId}: the provider answered intent {Intent} but the payment already carries {Recorded}; keeping the recorded one",
                payment.OrderId, intentId, payment.PaymentIntentId);
        }

        if (payment.MethodKind != methodKind || payment.Provider != settlingProvider)
        {
            payment.MethodKind = methodKind;
            payment.Provider = settlingProvider;
        }

        payment.PaymentAccountId = settlingAccount; // a retry may settle through another account

        await own.SaveChangesAsync(ct);
        return (payment.PaymentIntentId, payment.Status);
    }
}
