using MassTransit;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Catalog;
using ThreeCommerce.Ordering.Domain;

namespace ThreeCommerce.Ordering.Infrastructure.Projections;

/// <summary>
/// Keeps the local <see cref="ProductStatusCopy"/> current from Catalog's <see cref="ProductStatusChanged"/> (ADR-0079).
/// Versioned by <c>AsOf</c> (the outbox does not keep publish order) and Deleted is terminal, so a redelivered or
/// overtaken message never makes a product sellable again. Two first deliveries racing on the same product fail one
/// insert on the key; the retry then finds the row and applies the guard.
/// </summary>
public sealed class ProductStatusChangedConsumer(OrderingDbContext db) : IConsumer<ProductStatusChanged>
{
    public async Task Consume(ConsumeContext<ProductStatusChanged> context)
    {
        var m = context.Message;
        var copy = await db.ProductStatusCopies.SingleOrDefaultAsync(p => p.ProductId == m.ProductId, context.CancellationToken);
        if (copy is null)
        {
            db.ProductStatusCopies.Add(new ProductStatusCopy { ProductId = m.ProductId, TenantId = m.TenantId, Status = m.Status, AsOf = m.AsOf });
        }
        else if (!copy.Apply(m.TenantId, m.Status, m.AsOf))
        {
            return;
        }

        await db.SaveChangesAsync(context.CancellationToken);
    }
}

/// <summary>
/// Keeps the local <see cref="ProductPublicationCopy"/> current from Catalog's <see cref="ProductPublicationChanged"/>
/// (ADR-0079), one row per (product, storefront), versioned by <c>AsOf</c>.
/// </summary>
public sealed class ProductPublicationChangedConsumer(OrderingDbContext db) : IConsumer<ProductPublicationChanged>
{
    public async Task Consume(ConsumeContext<ProductPublicationChanged> context)
    {
        var m = context.Message;
        var copy = await db.ProductPublicationCopies.SingleOrDefaultAsync(
            p => p.ProductId == m.ProductId && p.StorefrontId == m.StorefrontId, context.CancellationToken);
        if (copy is null)
        {
            db.ProductPublicationCopies.Add(new ProductPublicationCopy
            {
                ProductId = m.ProductId,
                StorefrontId = m.StorefrontId,
                TenantId = m.TenantId,
                Published = m.Published,
                AsOf = m.AsOf,
            });
        }
        else if (!copy.Apply(m.TenantId, m.Published, m.AsOf))
        {
            return;
        }

        await db.SaveChangesAsync(context.CancellationToken);
    }
}
