using MassTransit;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Catalog;
using ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;
using ThreeCommerce.Ordering.Domain;

namespace ThreeCommerce.Ordering.Infrastructure.Projections;

/// <summary>Keeps the local ProductTypeShippingPolicyCopy current from Catalog's policy events (ADR-0008), versioned by
/// <c>AsOf</c> (ADR-0100) so an overtaken policy never decides which lines ship.</summary>
public sealed class ProductTypeShippingPolicyChangedConsumer(OrderingDbContext db)
    : IConsumer<ProductTypeShippingPolicyChanged>
{
    public async Task Consume(ConsumeContext<ProductTypeShippingPolicyChanged> context)
    {
        var m = context.Message;
        var copy = await db.ProductTypeShippingPolicyCopies
            .SingleOrDefaultAsync(p => p.TenantId == m.TenantId, context.CancellationToken);
        if (copy is null)
        {
            copy = new ProductTypeShippingPolicyCopy { TenantId = m.TenantId };
            db.ProductTypeShippingPolicyCopies.Add(copy);
        }
        else if (!ProjectionVersion.Accepts(copy.AsOf, m.AsOf))
        {
            return; // an older (overtaken or retried) message: the copy already holds newer state (ADR-0100)
        }

        copy.RequiresShippingTypes = m.RequiresShippingTypes;
        copy.AsOf = ProjectionVersion.Next(copy.AsOf, m.AsOf);
        await db.SaveChangesAsync(context.CancellationToken);
    }
}
