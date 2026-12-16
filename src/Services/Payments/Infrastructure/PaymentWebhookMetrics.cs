using System.Diagnostics.Metrics;

namespace ThreeCommerce.Payments.Infrastructure;

/// <summary>
/// Webhook events whose payment intent was not known on arrival (ADR-0075), exported through the service's OTel
/// pipeline (the meter is added in Payments' Program.cs) → collector → Prometheus/Mimir, for the unmatched-webhook
/// alerts (audit WP C3). <c>accepted</c> and <c>expired</c> are the ones to page on: each is a provider event — possibly
/// a captured payment — that never reached its payment. The same meter carries the orphan-payment counters of ADR-0076
/// (payments for cancelled orders, refunded automatically).
/// </summary>
public static class PaymentWebhookMetrics
{
    public const string MeterName = "3commerce.payments";

    private static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> Unmatched = Meter.CreateCounter<long>(
        "payments_webhook_unmatched_total",
        description: "Webhook events for an unknown payment intent, by outcome: deferred (answered 409 for a redelivery), resolved (matched on a later delivery), accepted (retry window over, recorded unmatched), expired (the provider stopped redelivering, purged unmatched).");

    private static readonly Gauge<long> Backlog = Meter.CreateGauge<long>(
        "payments_webhook_unmatched_backlog",
        description: "Webhook events waiting for their payment intent, as of the last unmatched-event change.");

    /// <param name="outcome">deferred | resolved | accepted | expired</param>
    private static readonly Counter<long> OrphanRefunds = Meter.CreateCounter<long>(
        "payments_orphan_payment_refunded_total",
        description: "Payments that succeeded for an order already cancelled, booked and refunded in full automatically (ADR-0076), by trigger: late_success (the success webhook found the order cancelled) or order_cancelled (the cancellation arrived after the payment had succeeded).");

    private static readonly Counter<long> CancelledOrderPayments = Meter.CreateCounter<long>(
        "payments_cancelled_order_payment_total",
        description: "What OrderCancelled did to the order's payment (ADR-0076), by outcome: voided (intent cancelled at the provider), voided_without_intent (never got one), already_succeeded / not_cancellable (the provider could not cancel it; a success is refunded), refunded (it had already succeeded), none (no open payment).");

    private static readonly Counter<long> SignerRefused = Meter.CreateCounter<long>(
        "payments_webhook_signer_refused_total",
        description: "Webhook events with a valid signature that were NOT applied because none of the secrets that signed them belongs to the account that settled the payment (ADR-0092), by event kind. A steady trickle is another account's endpoint receiving the event too; a burst is worth a look.");

    private static readonly Counter<long> Conflicts = Meter.CreateCounter<long>(
        "payments_webhook_conflict_total",
        description: "Webhook events that lost a race with another change of the same payment (ADR-0094) — a concurrent dispute event, a refund committing meanwhile — by event kind: nothing was applied or recorded, the delivery was answered 409 and the provider redelivers it. A trickle is normal (Stripe sends dispute events in pairs); a steady rate on one payment is worth a look.");

    public static void RecordConflict(string kind) =>
        Conflicts.Add(1, new KeyValuePair<string, object?>("kind", kind));

    public static void RecordSignerRefused(string kind) =>
        SignerRefused.Add(1, new KeyValuePair<string, object?>("kind", kind));

    public static void RecordOrphanRefund(string trigger) =>
        OrphanRefunds.Add(1, new KeyValuePair<string, object?>("trigger", trigger));

    public static void RecordCancelledOrderPayment(string outcome) =>
        CancelledOrderPayments.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public static void Record(string outcome, long count = 1)
    {
        if (count > 0)
        {
            Unmatched.Add(count, new KeyValuePair<string, object?>("outcome", outcome));
        }
    }

    public static void RecordBacklog(long backlog) => Backlog.Record(backlog);
}
