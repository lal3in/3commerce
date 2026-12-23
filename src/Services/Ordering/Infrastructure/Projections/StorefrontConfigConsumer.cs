using MassTransit;
using ThreeCommerce.BuildingBlocks.Contracts.Catalog;
using ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;
using ThreeCommerce.Ordering.Domain;

namespace ThreeCommerce.Ordering.Infrastructure.Projections;

/// <summary>Keeps the local StorefrontTaxCopy current from Catalog's StorefrontConfigChanged events (ADR-0008).</summary>
public sealed class StorefrontConfigConsumer(OrderingDbContext db) : IConsumer<StorefrontConfigChanged>
{
    public async Task Consume(ConsumeContext<StorefrontConfigChanged> context)
    {
        var m = context.Message;
        var copy = await db.StorefrontTaxCopies.FindAsync([m.StorefrontId], context.CancellationToken);
        if (copy is null)
        {
            copy = new StorefrontTaxCopy { StorefrontId = m.StorefrontId, Currency = m.Currency };
            db.StorefrontTaxCopies.Add(copy);
        }
        else if (IsStale(copy, m))
        {
            // Queue order is not publish order (outbox batches go out in parallel): an older snapshot must not
            // overwrite a newer one — e.g. re-open a store an operator just made private (ADR-0083).
            return;
        }

        Apply(copy, m);
        await db.SaveChangesAsync(context.CancellationToken);
    }

    /// <summary>
    /// Copies a config snapshot onto the read copy. Fields a pre-change publisher did not send arrive as their
    /// contract defaults (e.g. ADR-0063 P2 TaxJurisdiction = ""), so an old message still applies cleanly.
    /// </summary>
    public static void Apply(StorefrontTaxCopy copy, StorefrontConfigChanged m)
    {
        copy.TenantId = m.TenantId;
        copy.Currency = m.Currency;
        copy.TaxRateBasisPoints = m.TaxRateBasisPoints;
        copy.IsLive = m.IsLive;
        copy.TaxInclusive = m.TaxInclusive;
        copy.ShipToCountries = m.ShipToCountries?.ToList() ?? [];
        copy.DiscountBasisPoints = m.DiscountBps;
        copy.TaxJurisdiction = m.TaxJurisdiction ?? string.Empty;
        copy.SellerEstablishmentKey = m.SellerEstablishmentKey ?? string.Empty;
        // ADR-0083: no visibility = a publisher older than the field → not public until a newer message says otherwise.
        copy.Visibility = m.Visibility is { } v && Enum.IsDefined((StorefrontVisibility)v)
            ? (StorefrontVisibility)v
            : StorefrontVisibility.Private;
        copy.IsPreview = m.IsPreview;
        copy.AccessVersion = m.AccessVersion ?? string.Empty;
        copy.ConfigAsOf = ProjectionVersion.Next(copy.ConfigAsOf, m.AsOf);
    }

    /// <summary>
    /// True when the copy already holds a newer snapshot than <paramref name="m"/> — the shared rule of ADR-0100: ties
    /// apply; a message without AsOf applies only while the copy holds none (it is the oldest possible otherwise).
    /// </summary>
    public static bool IsStale(StorefrontTaxCopy copy, StorefrontConfigChanged m) =>
        !ProjectionVersion.Accepts(copy.ConfigAsOf, m.AsOf);
}
