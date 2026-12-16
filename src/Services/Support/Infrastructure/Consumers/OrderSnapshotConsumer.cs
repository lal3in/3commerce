using MassTransit;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Ordering;
using ThreeCommerce.BuildingBlocks.Contracts.Tax.Facts;
using ThreeCommerce.Support.Domain;

namespace ThreeCommerce.Support.Infrastructure.Consumers;

/// <summary>Keeps a local order read-copy so RMA amounts are derived server-side (BL-8).</summary>
public sealed class OrderSnapshotConsumer(SupportDbContext db) : IConsumer<OrderConfirmed>
{
    /// <summary>How many orders the endpoint consumes in parallel (one partition each).</summary>
    public const int Partitions = 16;

    /// <summary>
    /// Consumes <see cref="OrderConfirmed"/> one at a time PER ORDER on this consumer's endpoint, while different
    /// orders still run in parallel. Wire it with <c>.Endpoint(e => e.AddConfigureEndpointCallback(PartitionByOrder))</c>.
    /// <para>
    /// Two <see cref="OrderConfirmed"/> for one order with different message ids (which the inbox cannot dedupe)
    /// used to run concurrently. Each ran in the EF outbox's REPEATABLE READ transaction, whose snapshot is taken
    /// at the inbox lock, so both saw no snapshot, both inserted, and one failed with 23505 on
    /// <c>PK_OrderSnapshots</c> until a retry rescued it. <c>INSERT … ON CONFLICT DO NOTHING</c> does not help
    /// under REPEATABLE READ: a conflicting row committed after the snapshot raises 40001 instead.
    /// </para>
    /// <para>
    /// The partitioner sits on the endpoint's message pipe, OUTSIDE the per-consumer outbox filter, so the second
    /// message for an order only opens its transaction after the first has committed; it then sees the snapshot
    /// and is a no-op. It is per process: replicas competing on the queue can still race, and the retry policy
    /// covers that rarer case with the same end state.
    /// </para>
    /// </summary>
    public static void PartitionByOrder(IReceiveEndpointConfigurator endpoint) =>
        endpoint.UsePartitioner<OrderConfirmed>(endpoint.CreatePartitioner(Partitions), m => m.Message.OrderId);

    public async Task Consume(ConsumeContext<OrderConfirmed> context)
    {
        var m = context.Message;
        var existing = await db.OrderSnapshots.SingleOrDefaultAsync(o => o.OrderId == m.OrderId, context.CancellationToken);
        if (existing is not null)
        {
            // A re-delivered event only ever FILLS a missing owner (the support-order-owner backfill re-sends it for
            // snapshots projected before OrderConfirmed carried UserId). It never overwrites one already recorded,
            // and never touches the money — so a replay stays a no-op for everything else.
            // The same goes for a missing tenant (audit D3): filled from the event, never overwritten.
            var changed = false;
            if (existing.UserId is null && m.UserId is { } owner)
            {
                existing.UserId = owner;
                changed = true;
            }

            if (existing.TenantId is null && m.TenantId != Guid.Empty)
            {
                existing.TenantId = m.TenantId;
                changed = true;
            }

            if (changed)
            {
                await db.SaveChangesAsync(context.CancellationToken);
            }

            return;
        }

        db.OrderSnapshots.Add(Snapshot(m));
        await db.SaveChangesAsync(context.CancellationToken);
    }

    /// <summary>The read copy an <see cref="OrderConfirmed"/> projects to. Pure, so a replayed pre-change event can be
    /// checked in the unit lane (ADR-0055 back-compat pattern).</summary>
    public static OrderSnapshot Snapshot(OrderConfirmed m) =>
        new()
        {
            OrderId = m.OrderId,
            Email = m.Email,
            // The owner the customer endpoints are gated on (ADR-0018 amendment 2026-11-27). An event published before
            // the contract carried it — or a guest order — reads null, and those endpoints then answer 404.
            UserId = m.UserId,
            // The order's tenant (audit D3): binds the admin RMA surface and rides on the RMA's RefundRequested.
            TenantId = m.TenantId == Guid.Empty ? null : m.TenantId,
            GrossMinor = m.AmountMinor,
            Currency = m.Currency,
            // ADR-0077: whether the tax is inside the prices (AU GST / EU VAT) or was added on top (US/CA). A pre-P5 event
            // reads false, but its lines' tax is unknown (null below), so nothing is added for it.
            TaxInclusive = m.TaxInclusive,
            Lines = m.Lines.Select(l => new OrderSnapshotLine
            {
                Id = Guid.CreateVersion7(),
                OrderId = m.OrderId,
                // Ordering's line id (ADR-0063 P5), so an RMA refund can name the line it credits. A pre-P5 event
                // reads Guid.Empty, and that snapshot's refunds go out amount-only.
                OrderLineId = l.LineId,
                ProductId = l.ProductId,
                Title = l.Title,
                UnitPriceMinor = l.UnitPriceMinor,
                // The line's allocated share of the order discount (rma_disc). An OrderConfirmed
                // published before the contract carried it deserializes to 0 — the refund then falls
                // back to the list price, capped by GrossMinor, exactly as it behaved before.
                DiscountMinor = l.DiscountMinor,
                Quantity = l.Quantity,
                // The line's recorded tax (ADR-0063 P1) — what a return of it gives back on a tax-exclusive store and
                // what Payments reverses for it (ADR-0077). An event without tax facts (pre-P5, or a line Ordering never
                // recorded) reads NotRecorded: unknown, never "zero tax".
                TaxMinor = l.TaxCategory == TaxCategory.NotRecorded ? null : l.TaxMinor,
            }).ToList(),
        };
}
