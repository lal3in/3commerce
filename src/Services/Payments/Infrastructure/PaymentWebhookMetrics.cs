using System.Diagnostics.Metrics;

namespace ThreeCommerce.Payments.Infrastructure;

/// <summary>
/// Webhook events whose payment intent was not known on arrival (ADR-0075), exported through the service's OTel
/// pipeline (the meter is added in Payments' Program.cs) → collector → Prometheus/Mimir, for the unmatched-webhook
/// alerts (audit WP C3). <c>accepted</c> and <c>expired</c> are the ones to page on: each is a provider event — possibly
/// a captured payment — that never reached its payment.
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
    public static void Record(string outcome, long count = 1)
    {
        if (count > 0)
        {
            Unmatched.Add(count, new KeyValuePair<string, object?>("outcome", outcome));
        }
    }

    public static void RecordBacklog(long backlog) => Backlog.Record(backlog);
}
