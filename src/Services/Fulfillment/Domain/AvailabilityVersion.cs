namespace ThreeCommerce.Fulfillment.Domain;

/// <summary>
/// The availability counter of one (tenant, product, variant) — the <c>Version</c> of every
/// <c>InventoryAvailabilityChanged</c> for that key (ADR-0100). <c>AvailabilityNotifier</c> increments it with one
/// <c>INSERT … ON CONFLICT DO UPDATE</c> BEFORE it reads the quantity, so the row lock serialises the notifiers of one
/// key: a later notifier waits, then reads a quantity at least as new under a higher version. Catalog keeps the highest
/// version it has applied, so an overtaken message never restores an old stock figure. The value is a hybrid clock
/// (database microseconds since the epoch, or the previous version + 1 when larger), so a restore from backup never
/// makes the counter go back.
/// </summary>
public sealed class AvailabilityVersion
{
    public Guid TenantId { get; init; }

    public Guid ProductId { get; init; }

    /// <summary>The variant, or <see cref="Guid.Empty"/> for a single-SKU product (a key column can't be null).</summary>
    public Guid VariantKey { get; init; }

    public long Version { get; init; }
}
