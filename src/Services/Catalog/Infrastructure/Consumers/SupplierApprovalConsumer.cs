using MassTransit;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Entity;
using ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;
using ThreeCommerce.Catalog.Domain;

namespace ThreeCommerce.Catalog.Infrastructure.Consumers;

/// <summary>
/// Projects a supplier's approval state onto Catalog's local <see cref="SupplierApprovalCopy"/> read model
/// (DECISION A), fed by the Entity service's <see cref="SupplierApprovalChanged"/>. Each event carries the
/// current truth, so the upsert is idempotent — mirrors <c>CurrencyProjectionConsumer</c>. Storefront
/// availability and offer-as-price gate on this: an unapproved supplier's offer never counts. Versioned by <c>AsOf</c>
/// (ADR-0100), so an overtaken "approved" never re-approves a suspended supplier.
/// </summary>
public sealed class SupplierApprovalConsumer(CatalogDbContext db) : IConsumer<SupplierApprovalChanged>
{
    public async Task Consume(ConsumeContext<SupplierApprovalChanged> context)
    {
        var m = context.Message;
        var row = await db.SupplierApprovalCopies.SingleOrDefaultAsync(
            s => s.SupplierId == m.SupplierId, context.CancellationToken);
        if (row is null)
        {
            row = new SupplierApprovalCopy { SupplierId = m.SupplierId };
            db.SupplierApprovalCopies.Add(row);
        }
        else if (!ProjectionVersion.Accepts(row.AsOf, m.AsOf))
        {
            return; // an older (overtaken or retried) message: the row already holds newer state (ADR-0100)
        }

        row.TenantId = m.TenantId;
        row.Approved = m.Approved;
        row.UpdatedAt = context.SentTime ?? DateTimeOffset.UtcNow;
        row.AsOf = ProjectionVersion.Next(row.AsOf, m.AsOf);
        await db.SaveChangesAsync(context.CancellationToken);
    }
}
