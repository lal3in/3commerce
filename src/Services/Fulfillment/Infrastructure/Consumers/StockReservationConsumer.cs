using MassTransit;
using ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;

namespace ThreeCommerce.Fulfillment.Infrastructure.Consumers;

/// <summary>
/// Answers checkout's <see cref="ReserveStock"/> (ADR-0078): holds every warehouse line of the order, or nothing, and
/// says which lines are short. Checkout refuses a short cart with 409 BEFORE anything is charged. Idempotent per order
/// (the reservation row), and the answer leaves through the outbox only once the hold has committed.
/// </summary>
public sealed class StockReservationConsumer(ReservationService reservations) : IConsumer<ReserveStock>
{
    /// <summary>How many tenants' reservations the endpoint handles in parallel (one partition each).</summary>
    public const int Partitions = 16;

    /// <summary>
    /// One reservation at a time PER TENANT in this process (wire with
    /// <c>.Endpoint(e => e.AddConfigureEndpointCallback(PartitionByTenant))</c>). Two checkouts for the same item racing
    /// in REPEATABLE READ make one fail with 40001 and retry after a second; serialising a tenant's holds in-process
    /// turns that into a few milliseconds of queueing. Replicas can still race — the retry covers that, correctly.
    /// </summary>
    public static void PartitionByTenant(IReceiveEndpointConfigurator endpoint) =>
        endpoint.UsePartitioner<ReserveStock>(endpoint.CreatePartitioner(Partitions), m => m.Message.TenantId);

    public async Task Consume(ConsumeContext<ReserveStock> context)
    {
        var m = context.Message;
        var outcome = await reservations.ReserveAsync(
            m.TenantId, m.OrderId, m.Lines.Select(l => new ReservationLine(l.ProductId, l.VariantId, l.Quantity)).ToList(),
            m.ExpiresAt, context.CancellationToken);
        await context.RespondAsync(new StockReservationResult(
            m.OrderId, outcome.Reserved,
            outcome.Shortages.Select(s => new StockShortage(s.ProductId, s.VariantId, s.Requested, s.Available)).ToList()));
    }
}
