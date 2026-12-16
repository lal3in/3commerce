using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Domain.Ledger;
using ThreeCommerce.Payments.Infrastructure.Providers;

namespace ThreeCommerce.Payments.Infrastructure.Consumers;

/// <summary>
/// The single refund execution path (ADR-0014): ledger reversal + provider refund +
/// RefundCompleted. Idempotent on RefundId. Rejects refunds exceeding the remaining balance, and refunds of a payment that
/// was never captured (pending, failed, voided) or is disputed / charged back (ADR-0094). The payment row is locked before
/// the provider is called, so two refunds of one payment never both reach the provider on the same balance.
/// <para>
/// Every rejection is ANNOUNCED as <see cref="RefundFailed"/>, never just logged: a requester (the RMA
/// saga) that hears nothing back has no terminal state to move to and strands in RefundPending forever
/// — which is how a refund could silently never happen (rma_disc).
/// </para>
/// </summary>
public sealed class ExecuteRefundConsumer(
    PaymentsDbContext db,
    IPaymentProviderRegistry registry,
    PaymentModeResolver modeResolver,
    TimeProvider time,
    ILogger<ExecuteRefundConsumer> logger) : IConsumer<RefundRequested>
{
    public async Task Consume(ConsumeContext<RefundRequested> context)
    {
        var msg = context.Message;
        var ct = context.CancellationToken;
        if (await db.Refunds.AnyAsync(r => r.Id == msg.RefundId, ct))
        {
            return; // already executed
        }

        // The order's checkout payment, or — when the request names one — a renewal / usage charge's own payment
        // (renewal_usage_refund_path). A named charge must belong to the order the request names, if it names one.
        // A request that names its tenant (the admin endpoint, the orphan refund — ADR-0091) reaches only that tenant's
        // payment; one without (Support's RMA path, a request from before the field) is matched by order / charge alone.
        var payments = msg.TenantId is { } tenantId ? db.Payments.Where(p => p.TenantId == tenantId) : db.Payments;
        var paymentId = await (string.IsNullOrWhiteSpace(msg.ChargeReference)
                ? payments.Where(p => p.OrderId == msg.OrderId && p.Kind == PaymentKind.Order)
                : payments.Where(p => p.ChargeReference == msg.ChargeReference && (msg.OrderId == Guid.Empty || p.OrderId == msg.OrderId)))
            .Select(p => (Guid?)p.Id)
            .SingleOrDefaultAsync(ct);

        // The consumer outbox runs this in its transaction; anything else (a test host without the outbox) gets its own,
        // because the payment row lock below lasts only as long as a transaction.
        await using var ownTransaction = db.Database.IsRelational() && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct)
            : null;

        Payment? payment = null;
        if (paymentId is { } id)
        {
            // Lock the payment BEFORE the remaining-balance check and the provider call (audit E1 / money F5, ADR-0094): a
            // concurrent refund of the same payment waits here, then decides on the committed balance — it is refused
            // cleanly, or applied on top, but the provider is never asked to refund money this payment no longer holds.
            await PaymentRowLock.LockAsync(db, id, ct);
            if (await db.Refunds.AnyAsync(r => r.Id == msg.RefundId, ct))
            {
                return; // the same refund, asked for twice at once (ADR-0076 § 5), executed while this one waited
            }

            payment = await db.Payments.SingleAsync(p => p.Id == id, ct);
        }

        if (payment is null || payment.Status is PaymentStatus.Pending or PaymentStatus.Failed or PaymentStatus.Voided)
        {
            logger.LogWarning(
                "Refund {RefundId}: order {OrderId} / charge {ChargeReference} has no captured payment ({Status})",
                msg.RefundId, msg.OrderId, msg.ChargeReference, payment?.Status);
            PaymentOutcomeMetrics.RecordRefundFailed(RefundFailureReason.NoCapturedPayment);
            await context.Publish(new RefundFailed(
                msg.RefundId, msg.OrderId, msg.AmountMinor, RefundFailureReason.NoCapturedPayment,
                payment?.Status == PaymentStatus.Voided
                    ? "The payment was voided before it was captured: there is nothing to refund."
                    : msg.ChargeReference is { Length: > 0 }
                        ? $"Charge {msg.ChargeReference} has no captured payment to refund."
                        : "The order has no captured payment to refund."));
            await CommitAsync(ownTransaction, ct);
            return;
        }

        // A disputed or charged-back payment is not refundable (audit E1 / money F2, ADR-0094): the dispute already reversed
        // what was still standing (without touching RefundedMinor), and the card network holds that money — a refund now
        // would hand the same gross back a second time. A won dispute (funds reinstated) makes the payment refundable again.
        if (payment.Status is PaymentStatus.Disputed or PaymentStatus.Chargeback)
        {
            logger.LogWarning(
                "Refund {RefundId}: payment {PaymentId} of order {OrderId} is {Status}; refused", msg.RefundId, payment.Id, payment.OrderId, payment.Status);
            PaymentOutcomeMetrics.RecordRefundFailed(RefundFailureReason.PaymentDisputed);
            await context.Publish(new RefundFailed(
                msg.RefundId, msg.OrderId, msg.AmountMinor, RefundFailureReason.PaymentDisputed, DisputedDetail(payment.Status)));
            await CommitAsync(ownTransaction, ct);
            return;
        }

        var remaining = payment.AmountMinor - payment.RefundedMinor;
        if (msg.AmountMinor <= 0 || msg.AmountMinor > remaining)
        {
            logger.LogWarning("Refund {RefundId}: amount {Amount} exceeds remaining {Remaining}", msg.RefundId, msg.AmountMinor, remaining);
            PaymentOutcomeMetrics.RecordRefundFailed(RefundFailureReason.AmountExceedsRemaining);
            await context.Publish(new RefundFailed(
                msg.RefundId, msg.OrderId, msg.AmountMinor, RefundFailureReason.AmountExceedsRemaining,
                $"Requested {msg.AmountMinor} but only {remaining} of the payment is still refundable."));
            await CommitAsync(ownTransaction, ct);
            return;
        }

        // Refund through the PSP that actually settled the sale (payment.Provider), not the host
        // default — otherwise a PayPal/Polar/Afterpay sale is refunded down Stripe's rail while the
        // ledger credits cash.{provider}, so rail and books disagree (ADR-0039).
        var provider = RefundProviderResolver.ForPayment(registry, modeResolver, payment.Provider);
        var result = await provider.RefundAsync(payment.PaymentIntentId, msg.AmountMinor, msg.RefundId.ToString(), ct);
        if (!result.Succeeded)
        {
            logger.LogWarning("Refund {RefundId}: provider declined", msg.RefundId);
            PaymentOutcomeMetrics.RecordRefundFailed(RefundFailureReason.ProviderDeclined);
            await context.Publish(new RefundFailed(
                msg.RefundId, msg.OrderId, msg.AmountMinor, RefundFailureReason.ProviderDeclined,
                "The payment provider declined the refund."));
            await CommitAsync(ownTransaction, ct);
            return;
        }

        db.Refunds.Add(new Refund
        {
            Id = msg.RefundId,
            TenantId = payment.TenantId,
            OrderId = payment.OrderId,
            PaymentIntentId = payment.PaymentIntentId,
            AmountMinor = msg.AmountMinor,
            Status = RefundStatus.Completed,
            CreatedAt = time.GetUtcNow(),
        });
        // Reverse into the storefront's own revenue/tax via its receivable bridge (phase 2c) when the
        // sale was storefront-attributed; otherwise the shared contra-revenue accounts.
        var accounts = payment.StorefrontId is { } sid
            ? await db.StorefrontLedgerAccounts.AsNoTracking().SingleOrDefaultAsync(x => x.StorefrontId == sid, ct)
            : null;

        // How much of the refund is tax and shipping income (ADR-0077): a refund that names its lines and shipping (an RMA)
        // reverses exactly those — the tax its lines state, the shipping it names — so the ledger agrees with the credit
        // note built from the same lines; an amount-only refund is pro-rated on the amount (banker's rounding); and the
        // refund that completes the payment takes whatever tax and shipping is still standing (read from the earlier
        // refund entries), so a payment refunded in parts nets both to exactly zero. A renewal / usage charge's TaxMinor is
        // the tax its own journal entry booked (Payment.ForSettledCharge reads it from the entry), so its reversal never
        // re-derives tax from today's rate or the subscription's price.
        var final = payment.RefundedMinor + msg.AmountMinor >= payment.AmountMinor;
        var before = await PaymentReversals.BeforeAsync(db, payment, accounts, ct);
        var (lineTax, attributedShipping) = Attribution(msg);
        var split = ReversalSplit.For(
            payment.AmountMinor, payment.TaxMinor, payment.ShippingMinor, msg.AmountMinor, lineTax, attributedShipping, final, before);
        var taxPortion = split.TaxMinor;
        var shippingPortion = split.ShippingMinor;

        // ADR-0063 § 16: an OSS sale's tax comes back from each destination's OSS account (the last refund closes them exactly).
        var ossReversal = await OssTaxReversals.ForAsync(
            db, payment, accounts?.TaxAccountCode, taxPortion, final, ct);
        db.JournalEntries.Add(Ledger.Refund(
            msg.RefundId, payment.OrderId, msg.AmountMinor, taxPortion, payment.Currency, time.GetUtcNow(),
            payment.MethodKind, payment.Provider, accounts?.RevenueAccountCode, accounts?.TaxAccountCode, accounts?.ReceivableAccountCode,
            shippingPortion, accounts?.ShippingAccountCode, payment.StorefrontId,
            payment.Kind == PaymentKind.Order ? null : $"Refund {msg.RefundId} of charge {payment.ChargeReference} via {payment.MethodKind}",
            ossReversal));

        payment.RefundedMinor += msg.AmountMinor;
        var fullyRefunded = payment.RefundedMinor >= payment.AmountMinor;
        if (fullyRefunded)
        {
            payment.Status = PaymentStatus.Refunded;
        }

        await db.SaveChangesAsync(ct);
        await CommitAsync(ownTransaction, ct);
        PaymentOutcomeMetrics.RecordRefundCompleted();
        // The credit-note attribution (ADR-0063 P5) rides through untouched: the Invoicing service credits the lines it
        // names, and the ledger above reversed the same tax and shipping (ADR-0077).
        await context.Publish(new RefundCompleted(
            msg.RefundId, payment.OrderId, msg.AmountMinor, fullyRefunded, payment.ChargeReference,
            Lines: msg.Lines, ShippingMinor: msg.ShippingMinor, Kind: msg.Kind));
    }

    /// <summary>Why a disputed / charged-back payment cannot be refunded — shown to the operator (RMA queue, admin refund).</summary>
    public static string DisputedDetail(PaymentStatus status) => status == PaymentStatus.Chargeback
        ? "The payment was charged back (dispute lost): the card network already returned the money, so it cannot be refunded."
        : "The payment is under dispute: the card network holds the disputed money. Refund only after the dispute is won.";

    /// <summary>Ends the transaction this consumer opened itself (none inside the consumer outbox, which commits its own).</summary>
    private static async Task CommitAsync(IDbContextTransaction? ownTransaction, CancellationToken ct)
    {
        if (ownTransaction is not null)
        {
            await ownTransaction.CommitAsync(ct);
        }
    }

    /// <summary>
    /// The refund's own attribution (ADR-0063 P5, ADR-0077): the shipping it names and Σ the tax its lines state. Both null
    /// for an amount-only refund, and for lines that do not add up to the amount with the shipping (P5's identity — never
    /// produced by Support; such a request is treated as amount-only rather than trusted). The line tax alone is null when
    /// any line's tax is unknown (an RMA on a snapshot from before ADR-0077) or impossible (negative, above its amount):
    /// the tax is then pro-rated, while the named shipping still holds.
    /// </summary>
    internal static (long? LineTaxMinor, long? ShippingMinor) Attribution(RefundRequested msg)
    {
        if (msg.Lines is not { } lines || lines.Any(l => l.AmountMinor < 0) || msg.ShippingMinor is < 0
            || lines.Sum(l => l.AmountMinor) + (msg.ShippingMinor ?? 0) != msg.AmountMinor)
        {
            return (null, null);
        }

        var shipping = msg.ShippingMinor ?? 0;
        return lines.Any(l => l.TaxMinor is not { } tax || tax < 0 || tax > l.AmountMinor)
            ? (null, shipping)
            : (lines.Sum(l => l.TaxMinor!.Value), shipping);
    }
}
