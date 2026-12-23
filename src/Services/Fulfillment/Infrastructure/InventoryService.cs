using Microsoft.EntityFrameworkCore;
using ThreeCommerce.Fulfillment.Domain;

namespace ThreeCommerce.Fulfillment.Infrastructure;

/// <summary>
/// Inventory locations and on-hand stock (mt4_1). Locations are linked to an owning Entity;
/// stock is fed per (product, variant, location) by admins or supplier feeds.
/// </summary>
public sealed class InventoryService(FulfillmentDbContext db, TimeProvider clock, AvailabilityNotifier availability)
{
    public async Task<InventoryLocation> CreateLocationAsync(
        Guid tenantId, Guid entityId, Guid? addressId, string name, LocationKind kind, CancellationToken ct,
        Func<InventoryLocation, CancellationToken, Task>? staged = null)
    {
        var location = InventoryLocation.Create(tenantId, entityId, addressId, name, kind, clock.GetUtcNow());
        db.InventoryLocations.Add(location);
        if (staged is not null)
        {
            await staged(location, ct); // the admin audit commits in this SaveChanges (ADR-0098)
        }

        await db.SaveChangesAsync(ct);
        return location;
    }

    public Task<List<InventoryLocation>> ListLocationsAsync(Guid tenantId, CancellationToken ct) =>
        db.InventoryLocations.AsNoTracking()
            .Where(l => l.TenantId == tenantId)
            .OrderBy(l => l.Name)
            .ToListAsync(ct);

    /// <summary>
    /// Stock feed: set the absolute on-hand for a (product, variant) at a location, creating the
    /// row on first sight. Validates the location belongs to the tenant.
    /// </summary>
    public async Task<InventoryItem> SetStockAsync(
        Guid tenantId, Guid locationId, Guid productId, Guid? variantId, int onHand, CancellationToken ct,
        Func<InventoryItem, int, CancellationToken, Task>? staged = null)
    {
        await using var scope = await availability.BeginAtomicAsync(ct);
        var locationExists = await db.InventoryLocations
            .AnyAsync(l => l.Id == locationId && l.TenantId == tenantId, ct);
        if (!locationExists)
        {
            throw new FulfillmentRuleException("Inventory location not found for this tenant.");
        }

        var item = await db.InventoryItems.SingleOrDefaultAsync(
            i => i.TenantId == tenantId && i.LocationId == locationId
                 && i.ProductId == productId && i.VariantId == variantId, ct);

        var before = item?.QuantityOnHand ?? 0;
        if (item is null)
        {
            item = InventoryItem.Create(tenantId, locationId, productId, variantId, onHand, clock.GetUtcNow());
            db.InventoryItems.Add(item);
        }
        else
        {
            item.SetOnHand(onHand, clock.GetUtcNow());
        }

        if (staged is not null)
        {
            await staged(item, before, ct); // the admin audit commits in this SaveChanges (ADR-0098)
        }

        await db.SaveChangesAsync(ct);
        await availability.PublishAsync(tenantId, [(productId, variantId)], ct);
        await scope.CommitAsync(ct);
        return item;
    }

    /// <summary>
    /// Republish <c>InventoryAvailabilityChanged</c> for every (product, variant) the tenant holds stock rows for, at the
    /// current version (audit E8, ADR-0101). Catalog's stock figure is a mirror; if it was corrupted or an event was
    /// lost, this restores it from Fulfillment's rows. Idempotent and safe to run any time: each key gets a fresh
    /// version, so Catalog applies it over whatever it holds. Done in batches (one transaction each); <paramref name="staged"/>
    /// (the admin audit) commits in the last batch with the total. Returns the number of keys republished.
    /// </summary>
    public async Task<int> RepublishAvailabilityAsync(
        Guid tenantId, CancellationToken ct, Func<int, CancellationToken, Task>? staged = null, int batchSize = 200)
    {
        var keys = (await db.InventoryItems.AsNoTracking()
                .Where(i => i.TenantId == tenantId)
                .Select(i => new { i.ProductId, i.VariantId })
                .Distinct()
                .ToListAsync(ct))
            .Select(k => (k.ProductId, k.VariantId))
            .OrderBy(k => k.ProductId).ThenBy(k => k.VariantId ?? Guid.Empty)
            .ToList();

        var batches = keys.Chunk(batchSize).ToList();
        if (batches.Count == 0)
        {
            batches.Add([]);
        }

        for (var b = 0; b < batches.Count; b++)
        {
            await using var scope = await availability.BeginAtomicAsync(ct);
            if (b == batches.Count - 1 && staged is not null)
            {
                await staged(keys.Count, ct);
            }

            await availability.PublishAsync(tenantId, batches[b], ct);
            await scope.CommitAsync(ct);
        }

        return keys.Count;
    }

    public Task<List<InventoryItem>> ListStockAsync(Guid tenantId, Guid? productId, CancellationToken ct)
    {
        var query = db.InventoryItems.AsNoTracking().Where(i => i.TenantId == tenantId);
        if (productId is { } pid)
        {
            query = query.Where(i => i.ProductId == pid);
        }

        return query.OrderBy(i => i.ProductId).ToListAsync(ct);
    }

    /// <summary>Total sellable stock for a (product, variant) summed across active locations.</summary>
    public async Task<int> AvailableAsync(Guid tenantId, Guid productId, Guid? variantId, CancellationToken ct)
    {
        var rows = await db.InventoryItems.AsNoTracking()
            .Where(i => i.TenantId == tenantId && i.ProductId == productId && i.VariantId == variantId)
            .Join(db.InventoryLocations.AsNoTracking().Where(l => l.Status == LocationStatus.Active),
                i => i.LocationId, l => l.Id, (i, _) => i)
            .Select(i => new { i.QuantityOnHand, i.QuantityReserved })
            .ToListAsync(ct);
        return rows.Sum(r => Math.Max(0, r.QuantityOnHand - r.QuantityReserved));
    }
}
