using MassTransit;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Catalog;
using ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;
using ThreeCommerce.Ordering.Domain;

namespace ThreeCommerce.Ordering.Infrastructure.Projections;

/// <summary>Keeps the local PromotionCopy current from Catalog's PromotionChanged events (ADR-0051 /
/// ADR-0008). Idempotent upsert: every field is assigned on BOTH the insert and the update path, so a
/// redelivered or re-published message converges on the same row rather than duplicating it. Versioned by
/// <c>AsOf</c> (ADR-0100): an overtaken message never revives a deactivated promotion or an old discount.</summary>
public sealed class PromotionChangedConsumer(OrderingDbContext db) : IConsumer<PromotionChanged>
{
    public async Task Consume(ConsumeContext<PromotionChanged> context)
    {
        var m = context.Message;
        var copy = await db.PromotionCopies.SingleOrDefaultAsync(
            p => p.PromotionId == m.PromotionId, context.CancellationToken);
        if (copy is null)
        {
            copy = new PromotionCopy { PromotionId = m.PromotionId };
            db.PromotionCopies.Add(copy);
        }
        else if (!ProjectionVersion.Accepts(copy.AsOf, m.AsOf))
        {
            return; // an older (overtaken or retried) message: the copy already holds newer state (ADR-0100)
        }

        copy.TenantId = m.TenantId;
        copy.StorefrontId = m.StorefrontId;
        copy.Name = m.Name;
        copy.Currency = m.Currency;
        copy.Scope = m.Scope;
        copy.ProductId = m.ProductId;
        copy.MinimumAmountMinor = m.MinimumAmountMinor;
        copy.MinimumQuantity = m.MinimumQuantity;
        copy.GrantsFreeShipping = m.GrantsFreeShipping;
        copy.PercentOff = m.PercentOff;
        copy.DiscountAmountMinor = m.DiscountAmountMinor;
        copy.Combinable = m.Combinable;
        copy.AppliesToRenewals = m.AppliesToRenewals;
        copy.Active = m.Active;
        copy.ActiveFrom = m.ActiveFrom;
        copy.ActiveUntil = m.ActiveUntil;
        // Coupon fields (ADR-0052). RedeemedCount is deliberately NOT assigned: it is Ordering-owned state
        // (how many times the coupon has actually been spent here), so a re-projection or a redelivery must
        // never reset the cap — that would hand out a limited code all over again.
        copy.Code = m.Code;
        copy.MaxRedemptions = m.MaxRedemptions;
        copy.MaxRedemptionsPerCustomer = m.MaxRedemptionsPerCustomer;
        copy.AsOf = ProjectionVersion.Next(copy.AsOf, m.AsOf);
        await db.SaveChangesAsync(context.CancellationToken);
    }
}
