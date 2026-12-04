using MassTransit;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Catalog;
using ThreeCommerce.Catalog.Domain;

namespace ThreeCommerce.Catalog.Infrastructure;

/// <summary>
/// The sellability facts Catalog tells other services about (ADR-0079): a product's sale status and its publication
/// on each storefront. Ordering refuses to sell anything these facts do not show as Active and Published there.
/// Every caller publishes BEFORE its <c>SaveChanges</c>, so the event rides the same bus-outbox transaction as the change.
/// </summary>
public static class ProductFacts
{
    public static ProductStatusChanged StatusOf(Product product) =>
        new(product.TenantId, product.Id, SaleStatusOf(product.Status), product.UpdatedAt);

    public static ProductStatusChanged Deleted(Product product, DateTimeOffset now) =>
        new(product.TenantId, product.Id, ProductSaleStatus.Deleted, now);

    public static ProductPublicationChanged PublicationOf(ProductPublication publication) =>
        new(publication.TenantId, publication.ProductId, publication.StorefrontId,
            publication.State == PublicationState.Published, publication.UpdatedAt);

    public static ProductSaleStatus SaleStatusOf(ProductStatus status) =>
        status == ProductStatus.Active ? ProductSaleStatus.Active : ProductSaleStatus.Inactive;
}

/// <summary>
/// Re-publishes every product's sale status and every publication of a tenant (ADR-0079): the backfill for copies that
/// predate the facts, and the repair for a consumer that missed one. Idempotent — each message carries the entity's own
/// <c>UpdatedAt</c> as <c>AsOf</c>, so a consumer that already holds the same or a newer state ignores it. Runs in
/// batches, each committed with its outbox rows, so a large catalog never builds one huge transaction.
/// </summary>
public sealed class ProductFactsRepublisher(CatalogDbContext db, IPublishEndpoint publisher)
{
    public const int BatchSize = 500;

    public async Task<ProductFactsRepublished> RepublishAsync(Guid tenantId, CancellationToken ct)
    {
        var products = 0;
        Guid? after = null;
        while (true)
        {
            var batch = await db.Products.AsNoTracking()
                .Where(p => p.TenantId == tenantId && (after == null || p.Id.CompareTo(after.Value) > 0))
                .OrderBy(p => p.Id)
                .Take(BatchSize)
                .Select(p => new { p.Id, p.TenantId, p.Status, p.UpdatedAt })
                .ToListAsync(ct);
            if (batch.Count == 0)
            {
                break;
            }

            foreach (var p in batch)
            {
                await publisher.Publish(new ProductStatusChanged(p.TenantId, p.Id, ProductFacts.SaleStatusOf(p.Status), p.UpdatedAt), ct);
            }

            await db.SaveChangesAsync(ct);
            products += batch.Count;
            after = batch[^1].Id;
        }

        // Publications of products that still exist (a deleted product's publications are orphans — no FK — and its
        // Deleted status already makes it unsellable everywhere).
        var publications = 0;
        Guid? afterPublication = null;
        while (true)
        {
            var batch = await db.ProductPublications.AsNoTracking()
                .Where(pub => pub.TenantId == tenantId
                    && (afterPublication == null || pub.Id.CompareTo(afterPublication.Value) > 0)
                    && db.Products.Any(p => p.Id == pub.ProductId))
                .OrderBy(pub => pub.Id)
                .Take(BatchSize)
                .Select(pub => new { pub.Id, pub.TenantId, pub.ProductId, pub.StorefrontId, pub.State, pub.UpdatedAt })
                .ToListAsync(ct);
            if (batch.Count == 0)
            {
                break;
            }

            foreach (var pub in batch)
            {
                await publisher.Publish(new ProductPublicationChanged(
                    pub.TenantId, pub.ProductId, pub.StorefrontId, pub.State == PublicationState.Published, pub.UpdatedAt), ct);
            }

            await db.SaveChangesAsync(ct);
            publications += batch.Count;
            afterPublication = batch[^1].Id;
        }

        return new ProductFactsRepublished(tenantId, products, publications);
    }
}

public sealed record ProductFactsRepublished(Guid TenantId, int Products, int Publications);
