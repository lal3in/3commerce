using MassTransit;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using ThreeCommerce.BuildingBlocks.Contracts.Ordering;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Infrastructure.Providers;

namespace ThreeCommerce.Payments.Infrastructure.Consumers;

/// <summary>
/// An order was cancelled (ADR-0076, audit A6 / money F7): its checkout timed out (ADR-0073), its payment failed, its
/// authorization was refused (ADR-0074 § 5), or an operator cancelled it unpaid. Payments makes sure it is not charged:
/// <list type="bullet">
/// <item>it records the cancellation (<see cref="OrderCancellation"/>), so a later authorization for the order is refused
/// and a later success for it is refunded instead of confirming anything;</item>
/// <item>an open payment (Pending, or Failed — a shopper can still retry a declined card on the same intent) is cancelled at
/// its provider when it has an intent, through the keyed registry like a refund, and marked <see cref="PaymentStatus.Voided"/>
/// — also when it never got an intent (the provider call threw, ADR-0075) or when the provider could not cancel it any more
/// (then its success webhook books the sale and the automatic refund);</item>
/// <item>a payment that had ALREADY succeeded (its webhook beat the cancellation here) is refunded in full now
/// (<see cref="CancelledOrderPayments"/>).</item>
/// </list>
/// Idempotent: the cancellation is recorded once, a voided payment is left alone, and the refund id is derived from the
/// payment, so a redelivery asks for the same refund. Named for its service: Ordering's <c>OrderStatusConsumer</c> also
/// consumes <see cref="OrderCancelled"/>, and a shared class name would make the two compete for one queue (ADR-0060).
/// </summary>
public sealed class PaymentsOrderCancelledConsumer(
    PaymentsDbContext db,
    IPaymentProviderRegistry registry,
    PaymentModeResolver modeResolver,
    CancelledOrderPayments cancelledOrders,
    TimeProvider time,
    ILogger<PaymentsOrderCancelledConsumer> logger) : IConsumer<OrderCancelled>
{
    /// <summary>The longest cancellation reason kept (the column's length).</summary>
    private const int MaxReason = 500;

    public async Task Consume(ConsumeContext<OrderCancelled> context)
    {
        var msg = context.Message;
        var ct = context.CancellationToken;

        if (await db.OrderCancellations.FindAsync([msg.OrderId], ct) is null)
        {
            var reason = string.IsNullOrWhiteSpace(msg.Reason) ? "cancelled" : msg.Reason.Trim();
            db.OrderCancellations.Add(new OrderCancellation
            {
                OrderId = msg.OrderId,
                Reason = reason.Length > MaxReason ? reason[..MaxReason] : reason,
                CancelledAt = time.GetUtcNow(),
            });
        }

        var payment = await db.Payments.SingleOrDefaultAsync(p => p.OrderId == msg.OrderId && p.Kind == PaymentKind.Order, ct);
        var outcome = payment switch
        {
            null => "none",
            { Status: PaymentStatus.Pending or PaymentStatus.Failed } => await VoidAsync(payment, ct),
            { Status: PaymentStatus.Succeeded } => await RefundAsync(payment, ct),
            _ => "none", // already voided, refunded or disputed: nothing is open
        };

        await db.SaveChangesAsync(ct);
        PaymentWebhookMetrics.RecordCancelledOrderPayment(outcome);
        logger.LogInformation(
            "Order {OrderId} cancelled ({Reason}): payment {Outcome}", msg.OrderId, msg.Reason, outcome);
    }

    /// <summary>
    /// Cancels the open intent at the provider that would settle it (the payment's own PSP, resolved like a refund's) and
    /// marks the payment voided. Locally it is voided whatever the provider says: the order is gone, so a success that still
    /// arrives is an orphan for the success path to book and refund.
    /// </summary>
    private async Task<string> VoidAsync(Payment payment, CancellationToken ct)
    {
        string outcome;
        if (payment.PaymentIntentId.Length == 0)
        {
            // The provider call threw (or the process died before the intent id was written, ADR-0075): there is nothing to
            // cancel at the provider. A redelivered authorization for this order is refused from now on.
            outcome = "voided_without_intent";
        }
        else
        {
            var provider = RefundProviderResolver.ForPayment(registry, modeResolver, payment.Provider);
            var result = await provider.CancelAsync(payment.PaymentIntentId, CancelKey(payment.OrderId), ct);
            outcome = result.Outcome switch
            {
                PaymentCancelOutcome.Cancelled => "voided",
                PaymentCancelOutcome.AlreadySucceeded => "already_succeeded",
                _ => "not_cancellable",
            };
            if (result.Outcome != PaymentCancelOutcome.Cancelled)
            {
                logger.LogWarning(
                    "Order {OrderId} was cancelled but its intent {Intent} could not be ({Outcome}); its success will be booked and refunded automatically",
                    payment.OrderId, payment.PaymentIntentId, result.Outcome);
            }
        }

        payment.Status = PaymentStatus.Voided;
        return outcome;
    }

    private async Task<string> RefundAsync(Payment payment, CancellationToken ct)
    {
        await cancelledOrders.RefundAsync(payment, "order_cancelled", ct);
        return "refunded";
    }

    /// <summary>The provider idempotency key of an order's intent cancellation.</summary>
    public static string CancelKey(Guid orderId) => $"cancel-{orderId}";
}
