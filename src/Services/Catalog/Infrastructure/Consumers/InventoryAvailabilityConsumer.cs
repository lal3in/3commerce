using MassTransit;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;
using ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;

namespace ThreeCommerce.Catalog.Infrastructure.Consumers;

/// <summary>
/// Mirrors Fulfillment-owned availability onto Catalog's variant stock read model (ADR-0028).
/// Catalog never owns stock — it only reflects what Fulfillment reports. The message carries the
/// absolute available quantity, so applying it is idempotent. Versioned (ADR-0100): the message carries Fulfillment's
/// per-key availability <c>Version</c>, and an older one (overtaken in the parallel outbox delivery, or retried) is
/// dropped, so the mirror never steps back to an old stock figure.
/// </summary>
public sealed class InventoryAvailabilityConsumer(CatalogDbContext db) : IConsumer<InventoryAvailabilityChanged>
{
    public Task Consume(ConsumeContext<InventoryAvailabilityChanged> context)
    {
        var m = context.Message;
        return ApplyAsync(db, m.VariantId, m.Available, m.Version, context.CancellationToken);
    }

    /// <summary>
    /// Project availability onto the variant's stock. Product-level availability (no variant) is
    /// not mapped to a specific variant and is ignored by this v1 projection.
    /// </summary>
    public static async Task ApplyAsync(CatalogDbContext db, Guid? variantId, int available, long? version, CancellationToken ct)
    {
        if (variantId is not { } id)
        {
            return;
        }

        var variant = await db.Variants.SingleOrDefaultAsync(v => v.Id == id, ct);
        if (variant is null || !ProjectionVersion.Accepts(variant.StockVersion, version))
        {
            return;
        }

        variant.StockQuantity = Math.Max(0, available);
        variant.StockVersion = ProjectionVersion.Next(variant.StockVersion, version);
        await db.SaveChangesAsync(ct);
    }
}
