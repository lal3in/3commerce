using System.Globalization;
using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Contracts.Reference;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.Payments.Domain;

namespace ThreeCommerce.Payments.Infrastructure;

/// <summary>
/// Money for an order that no longer exists is given back (ADR-0076, audit A6 / money F7, decision D1). An order can be
/// cancelled while its payment is still open — the checkout's payment window ran out, the payment failed, the authorization
/// was refused, or an operator cancelled an unpaid order — and the payment can still succeed afterwards (a late webhook, a
/// shopper retrying a declined card on the same intent, a provider that charged while it reported a fault). Such an
/// "orphan" payment is booked like any sale, so the ledger matches the provider, and then refunded in full through the one
/// refund path (<see cref="RefundRequested"/> → <c>ExecuteRefundConsumer</c>: provider refund + ledger reversal). It never
/// publishes <see cref="PaymentSucceeded"/>: the order stays cancelled.
/// <para>
/// The refund id is DERIVED from the payment id (<see cref="RefundIdFor"/>), so every path that discovers the orphan —
/// the success webhook, a redelivered <c>OrderCancelled</c>, both at once — asks for the SAME refund: the refund consumer
/// executes it once (idempotent on the refund id) and the provider refunds it once (the refund id is its idempotency key).
/// </para>
/// </summary>
public sealed class CancelledOrderPayments(
    PaymentsDbContext db,
    IPublishEndpoint publisher,
    IAuditRecorder audit,
    IConfiguration configuration,
    ILogger<CancelledOrderPayments> logger)
{
    /// <summary>Who asks for the automatic refund, on <see cref="RefundRequested.RequestedBy"/> and the audit entry.</summary>
    public const string RequestedBy = "system:orphan-payment";

    /// <summary>The audit action of an automatic refund.</summary>
    public const string AuditAction = "payments.payment.orphan_refund";

    /// <summary>Whether Payments has recorded that this order was cancelled.</summary>
    public Task<bool> IsCancelledAsync(Guid orderId, CancellationToken ct) =>
        db.OrderCancellations.AnyAsync(c => c.OrderId == orderId, ct);

    /// <summary>
    /// Requests the full refund of a captured payment whose order was cancelled, in the caller's unit of work (bus outbox):
    /// the <see cref="RefundRequested"/>, its audit entry and whatever the caller booked commit together. Asks only for what
    /// is still unrefunded; nothing when that is zero.
    /// </summary>
    /// <param name="trigger">What found the orphan: <c>late_success</c> (the success webhook) or <c>order_cancelled</c>
    /// (the cancellation reached Payments after the payment had already succeeded) — the metric's label.</param>
    public async Task RefundAsync(Payment payment, string trigger, CancellationToken ct)
    {
        var amount = payment.AmountMinor - payment.RefundedMinor;
        if (amount <= 0)
        {
            return;
        }

        // Find also sees a cancellation the caller has just added in this unit of work.
        var cancellation = await db.OrderCancellations.FindAsync([payment.OrderId], ct);
        var why = cancellation?.Reason ?? "cancelled";
        var refundId = RefundIdFor(payment.Id);
        var reason = $"Order cancelled ({why}) before its payment succeeded — automatic refund";

        // The whole payment goes back, so no line attribution: an amount-only Cancellation refund (ADR-0063 P5).
        await publisher.Publish(
            new RefundRequested(refundId, payment.OrderId, amount, reason, RequestedBy, Kind: RefundKind.Cancellation),
            ct);

        // No tenant reaches Payments with a payment yet (audit WP D1 binds it), so the entry lands under the host default
        // tenant — like the admin refund endpoint's. The summary is ids and money only: no shopper data in the audit store.
        await audit.RecordAsync(
            AuditCategories.Mutation(
                CheckoutSettlement.HostDefaultTenantId(configuration), actorId: null, actorRole: "system", "Payment", payment.Id.ToString(),
                AuditAction,
                string.Create(
                    CultureInfo.InvariantCulture,
                    $"Order {payment.OrderId} {why}: refund {refundId} of {Money.Amount(amount, payment.Currency)} {payment.Currency} ({trigger})")),
            ct);

        logger.LogWarning(
            "Payment {PaymentId} (intent {Intent}) for CANCELLED order {OrderId} ({Why}) captured {Amount} {Currency}; booked and refunding it in full as {RefundId} ({Trigger})",
            payment.Id, payment.PaymentIntentId, payment.OrderId, why, amount, payment.Currency, refundId, trigger);
        PaymentWebhookMetrics.RecordOrphanRefund(trigger);
    }

    /// <summary>
    /// The automatic refund's id for a payment: a UUIDv7 that keeps the payment id's timestamp and version and flips a fixed
    /// mask over its random bits (the RFC 4122 variant bits stay), so it is the same on every path and every redelivery,
    /// yet never equal to the payment id itself.
    /// </summary>
    public static Guid RefundIdFor(Guid paymentId)
    {
        Span<byte> bytes = stackalloc byte[16];
        paymentId.TryWriteBytes(bytes, bigEndian: true, out _);
        ReadOnlySpan<byte> mask = [0x3F, 0x5A, 0xC3, 0x96, 0x0F, 0xE1, 0x2D, 0x78];
        for (var i = 0; i < mask.Length; i++)
        {
            bytes[8 + i] ^= mask[i]; // byte 8's top two bits (the variant) are outside the 0x3F mask
        }

        return new Guid(bytes, bigEndian: true);
    }
}
