using System.Diagnostics.Metrics;

namespace ThreeCommerce.Fulfillment.Infrastructure;

/// <summary>
/// Stock-reservation metrics (ADR-0078), exported through the service's OTel pipeline (the meter is added in
/// Fulfillment's Program.cs) → collector → Prometheus/Mimir, for the oversell / stock alerts of audit WP C3.
/// </summary>
public static class StockReservationMetrics
{
    public const string MeterName = "3commerce.fulfillment";

    private static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> Reservations = Meter.CreateCounter<long>(
        "fulfillment_stock_reservations_total", description: "Checkout stock reservations, by outcome (reserved | insufficient).");

    private static readonly Counter<long> EndedHolds = Meter.CreateCounter<long>(
        "fulfillment_stock_reservations_ended_total", description: "Checkout stock holds given back, by reason (released | expired).");

    private static readonly Counter<long> Shortfalls = Meter.CreateCounter<long>(
        "fulfillment_stock_shortfall_total", description: "Paid orders stock could not fully cover — put on an Inventory hold instead of shipping short.");

    public static void Reservation(bool reserved) =>
        Reservations.Add(1, new KeyValuePair<string, object?>("outcome", reserved ? "reserved" : "insufficient"));

    public static void Ended(string reason, int count = 1) =>
        EndedHolds.Add(count, new KeyValuePair<string, object?>("reason", reason));

    public static void Shortfall() => Shortfalls.Add(1);
}
