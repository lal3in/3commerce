using System.Diagnostics.Metrics;

namespace ThreeCommerce.Ordering.Infrastructure.Scheduling;

/// <summary>
/// Checkout-timeout metrics (ADR-0073), exported through the service's OTel pipeline (the meter is added in
/// Ordering's Program.cs) → collector → Prometheus/Mimir, for the stuck-saga alerts (audit WP C3).
/// </summary>
public static class CheckoutExpiryMetrics
{
    public const string MeterName = "3commerce.ordering";

    private static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> Swept = Meter.CreateCounter<long>(
        "ordering_checkout_expiry_swept_total", description: "Checkout sagas the expiry sweep timed out (sent CheckoutExpired).");

    private static readonly Gauge<long> Stuck = Meter.CreateGauge<long>(
        "ordering_checkout_stuck_sagas", description: "AwaitingPayment checkout sagas whose expiry was sent at least the grace ago without effect, at the last sweep.");

    private static readonly Gauge<long> Orphans = Meter.CreateGauge<long>(
        "ordering_checkout_orphan_attempts", description: "AwaitingPayment checkout attempts past the window + grace with no saga, at the last sweep.");

    public static void RecordSweep(int expired, int stuck, int orphanAttempts)
    {
        if (expired > 0)
        {
            Swept.Add(expired);
        }

        Stuck.Record(stuck);
        Orphans.Record(orphanAttempts);
    }
}
