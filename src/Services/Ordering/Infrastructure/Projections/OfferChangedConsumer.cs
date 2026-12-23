using MassTransit;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Catalog;
using ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;
using ThreeCommerce.Ordering.Domain;

namespace ThreeCommerce.Ordering.Infrastructure.Projections;

/// <summary>
/// Keeps the local OfferCopy current from Catalog's OfferChanged events (ADR-0008). Versioned by <c>AsOf</c> (ADR-0100):
/// queue order is not publish order, so an overtaken "active" never re-activates an offer an operator just deactivated.
/// Two first deliveries racing on one offer fail one insert on the key; the retry finds the row and applies the guard.
/// </summary>
public sealed class OfferChangedConsumer(OrderingDbContext db) : IConsumer<OfferChanged>
{
    public async Task Consume(ConsumeContext<OfferChanged> context)
    {
        var m = context.Message;
        var copy = await db.OfferCopies.SingleOrDefaultAsync(o => o.OfferId == m.OfferId, context.CancellationToken);
        if (copy is null)
        {
            copy = new OfferCopy { OfferId = m.OfferId };
            db.OfferCopies.Add(copy);
        }
        else if (!ProjectionVersion.Accepts(copy.AsOf, m.AsOf))
        {
            return; // an older (overtaken or retried) message: the copy already holds newer state (ADR-0100)
        }

        copy.TenantId = m.TenantId;
        copy.ProductId = m.ProductId;
        copy.VariantId = m.VariantId;
        copy.SupplierId = m.SupplierId;
        copy.FulfilmentType = m.FulfilmentType;
        copy.ProductType = m.ProductType;
        copy.PricingModel = m.PricingModel;
        copy.BillingPeriod = m.BillingPeriod;
        copy.Priority = m.Priority;
        copy.Active = m.Active;
        copy.SupplierCostMinor = m.SupplierCostMinor;
        copy.Currency = m.Currency;
        copy.PriceMinor = m.PriceMinor;
        copy.StorefrontId = m.StorefrontId;
        copy.ActiveFrom = m.ActiveFrom;
        copy.ActiveUntil = m.ActiveUntil;
        copy.AsOf = ProjectionVersion.Next(copy.AsOf, m.AsOf);
        await db.SaveChangesAsync(context.CancellationToken);
    }
}
