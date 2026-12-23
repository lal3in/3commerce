using MassTransit;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Entity;
using ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;
using ThreeCommerce.Ordering.Domain;

namespace ThreeCommerce.Ordering.Infrastructure.Projections;

/// <summary>
/// Keeps the local <see cref="SupplierApprovalCopy"/> current from the Entity service's
/// <see cref="SupplierApprovalChanged"/> (DECISION A / ADR-0008). Each event carries the current truth, so
/// the upsert is idempotent — mirrors <c>OfferChangedConsumer</c>. Checkout gates offer resolution on this.
/// Versioned by <c>AsOf</c> (ADR-0100): an overtaken "approved" never re-approves a suspended supplier.
/// </summary>
public sealed class SupplierApprovalChangedConsumer(OrderingDbContext db) : IConsumer<SupplierApprovalChanged>
{
    public async Task Consume(ConsumeContext<SupplierApprovalChanged> context)
    {
        var m = context.Message;
        var copy = await db.SupplierApprovalCopies.SingleOrDefaultAsync(
            s => s.SupplierId == m.SupplierId, context.CancellationToken);
        if (copy is null)
        {
            copy = new SupplierApprovalCopy { SupplierId = m.SupplierId };
            db.SupplierApprovalCopies.Add(copy);
        }
        else if (!ProjectionVersion.Accepts(copy.AsOf, m.AsOf))
        {
            return; // an older (overtaken or retried) message: the copy already holds newer state (ADR-0100)
        }

        copy.TenantId = m.TenantId;
        copy.Approved = m.Approved;
        copy.UpdatedAt = context.SentTime ?? DateTimeOffset.UtcNow;
        copy.AsOf = ProjectionVersion.Next(copy.AsOf, m.AsOf);
        await db.SaveChangesAsync(context.CancellationToken);
    }
}
