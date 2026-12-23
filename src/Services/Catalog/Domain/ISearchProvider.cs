using ThreeCommerce.BuildingBlocks.Contracts.Supply;

namespace ThreeCommerce.Catalog.Domain;

/// <summary>
/// The search seam (ADR-0020): Postgres FTS in v1; a dedicated engine can slot in
/// later, fed by the ProductUpserted events already on the bus.
/// </summary>
public interface ISearchProvider
{
    public Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken ct);
}

public record SearchQuery(
    string? Text,
    string? CategorySlug,
    IReadOnlyDictionary<string, string> AttributeFilters,
    int Page,
    int PageSize,
    // When set, prices are returned in this currency and products with no tenant-set price in it are hidden.
    string? Currency = null,
    // When set, only products of this type are returned (browse-by-type).
    ProductType? ProductType = null,
    // When set, only products PUBLISHED (not merely assigned) to this storefront are returned — public
    // storefront listings are scoped to their own published catalog. Null = unscoped (admin/global).
    Guid? StorefrontId = null);

public record ProductHit(
    Guid Id,
    string Slug,
    string Title,
    string Brand,
    long MinPriceMinor,
    string Currency,
    string? ImageUrl,
    ProductType ProductType,
    // Last change of the product row; feeds the storefront sitemap's <lastmod>. Additive: absent on older clients.
    DateTimeOffset? UpdatedAt = null);

public record SearchResult(IReadOnlyList<ProductHit> Hits, int TotalCount);
