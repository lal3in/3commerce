using MassTransit;
using ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;
using ThreeCommerce.BuildingBlocks.Contracts.Ordering;

namespace ThreeCommerce.Fulfillment.Infrastructure.Consumers;

/// <summary>
/// Gives a checkout's stock hold back (ADR-0078) when the order ends without a sale: <see cref="OrderCancelled"/> for
/// every reason (payment window timed out, payment not authorized, admin cancel), and <see cref="ReleaseStock"/> from a
/// checkout that gave up before recording the order. A confirmed hold is untouched; a <see cref="ReleaseStock"/> with no
/// hold yet leaves a tombstone so a late reservation is refused. Idempotent per order (the reservation row).
/// Queue <c>stock-reservation-release</c> — no other service consumes under that name.
/// </summary>
public sealed class StockReservationReleaseConsumer(ReservationService reservations)
    : IConsumer<OrderCancelled>, IConsumer<ReleaseStock>
{
    public Task Consume(ConsumeContext<OrderCancelled> context) =>
        reservations.ReleaseAsync(context.Message.OrderId, tenantId: null,
            $"order cancelled: {context.Message.Reason}", context.CancellationToken);

    public Task Consume(ConsumeContext<ReleaseStock> context) =>
        reservations.ReleaseAsync(context.Message.OrderId, context.Message.TenantId,
            $"checkout abandoned: {context.Message.Reason}", context.CancellationToken);
}
