namespace ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;

/// <summary>
/// Fulfillment (the single stock owner, ADR-0028) announces the new sellable availability for a
/// (product, variant). Catalog consumes it to keep its variant stock read model in sync — Catalog
/// never owns stock, it only mirrors. Idempotent: it carries the absolute available quantity.
/// <para>
/// ADR-0100 (audit E7): <see cref="Version"/> is Fulfillment's per-(tenant, product, variant) availability counter, taken
/// under a row lock before the quantity is read, so a higher version always carries a quantity read later. Catalog keeps
/// the highest version it has applied (ties apply). Null = a publisher older than the field: it applies only to a copy
/// that holds no version yet, else it counts as oldest.
/// </para>
/// </summary>
public record InventoryAvailabilityChanged(Guid TenantId, Guid ProductId, Guid? VariantId, int Available, long? Version = null);
