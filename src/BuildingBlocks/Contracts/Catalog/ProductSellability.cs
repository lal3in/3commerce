namespace ThreeCommerce.BuildingBlocks.Contracts.Catalog;

/// <summary>
/// Whether a product may be sold at all (ADR-0079). Crosses the bus and HTTP as a NUMBER — append, never renumber.
/// <see cref="Deleted"/> is terminal: product ids are UUIDv7 and never reused, so a consumer never brings a deleted
/// product back, whatever arrives after the tombstone.
/// </summary>
public enum ProductSaleStatus
{
    Active = 1,
    Inactive = 2,
    Deleted = 3,
}

/// <summary>
/// A product's sale status, published by Catalog on every product create, update and delete, and by the
/// republish-facts command (ADR-0079). Consumers keep their own copy and refuse to sell anything that is not
/// <see cref="ProductSaleStatus.Active"/>. <paramref name="AsOf"/> is when that truth was written (the product's
/// <c>UpdatedAt</c>, or the delete time): the bus outbox does not keep publish order, so a consumer applies a
/// message only when it is not older than the state it already holds.
/// </summary>
public record ProductStatusChanged(
    Guid TenantId,
    Guid ProductId,
    ProductSaleStatus Status,
    DateTimeOffset AsOf);

/// <summary>
/// Whether a product is published on one storefront (ADR-0079). Published by Catalog on publish, unpublish,
/// storefront duplication and the republish-facts command. Keyed by (product, storefront), so concurrent changes on
/// different storefronts never overwrite each other. <paramref name="AsOf"/> is the publication's <c>UpdatedAt</c>;
/// a consumer applies a message only when it is not older than the state it already holds.
/// </summary>
public record ProductPublicationChanged(
    Guid TenantId,
    Guid ProductId,
    Guid StorefrontId,
    bool Published,
    DateTimeOffset AsOf);

/// <summary>
/// Command (Catalog to itself, ADR-0079): re-publish one batch of a tenant's sellability facts, then send the next batch's
/// command. Products first (by id after <paramref name="AfterProductId"/>), then publications (after
/// <paramref name="AfterPublicationId"/>) once <paramref name="ProductsDone"/>. Each batch is its own outbox transaction,
/// so a large catalogue never builds one huge transaction or holds an HTTP request open; a redelivered batch re-publishes
/// the same facts, which consumers ignore by <c>AsOf</c>.
/// </summary>
public record RepublishProductFacts(
    Guid TenantId,
    Guid? AfterProductId = null,
    bool ProductsDone = false,
    Guid? AfterPublicationId = null);
