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
/// Re-publishes a tenant's sellability facts (ADR-0079), one batch per <see cref="RepublishProductFacts"/> command: the
/// backfill for copies that predate the facts, and the repair for a consumer that missed one. Idempotent — each message
/// carries the entity's own <c>UpdatedAt</c> as <c>AsOf</c>, so a consumer that already holds the same or a newer state
/// ignores it. Products first, then publications of products that still exist (a deleted product's publications are
/// orphans — no FK — and its Deleted status already makes it unsellable everywhere).
/// </summary>
public sealed class ProductFactsRepublisher(CatalogDbContext db, IPublishEndpoint publisher)
{
    public const int BatchSize = 500;

    /// <summary>Publishes one batch for <paramref name="command"/>; returns the next batch's command, or null when done.</summary>
    public async Task<RepublishProductFacts?> RepublishBatchAsync(RepublishProductFacts command, CancellationToken ct)
    {
        if (!command.ProductsDone)
        {
            var after = command.AfterProductId;
            var batch = await db.Products.AsNoTracking()
                .Where(p => p.TenantId == command.TenantId && (after == null || p.Id.CompareTo(after.Value) > 0))
                .OrderBy(p => p.Id)
                .Take(BatchSize)
                .Select(p => new { p.Id, p.TenantId, p.Status, p.UpdatedAt })
                .ToListAsync(ct);
            foreach (var p in batch)
            {
                await publisher.Publish(new ProductStatusChanged(p.TenantId, p.Id, ProductFacts.SaleStatusOf(p.Status), p.UpdatedAt), ct);
            }

            return batch.Count == BatchSize
                ? command with { AfterProductId = batch[^1].Id }
                : command with { ProductsDone = true };
        }

        var afterPublication = command.AfterPublicationId;
        var publications = await db.ProductPublications.AsNoTracking()
            .Where(pub => pub.TenantId == command.TenantId
                && (afterPublication == null || pub.Id.CompareTo(afterPublication.Value) > 0)
                && db.Products.Any(p => p.Id == pub.ProductId))
            .OrderBy(pub => pub.Id)
            .Take(BatchSize)
            .Select(pub => new { pub.Id, pub.TenantId, pub.ProductId, pub.StorefrontId, pub.State, pub.UpdatedAt })
            .ToListAsync(ct);
        foreach (var pub in publications)
        {
            await publisher.Publish(new ProductPublicationChanged(
                pub.TenantId, pub.ProductId, pub.StorefrontId, pub.State == PublicationState.Published, pub.UpdatedAt), ct);
        }

        return publications.Count == BatchSize ? command with { AfterPublicationId = publications[^1].Id } : null;
    }
}
