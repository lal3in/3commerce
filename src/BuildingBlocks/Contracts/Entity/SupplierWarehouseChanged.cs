namespace ThreeCommerce.BuildingBlocks.Contracts.Entity;

/// <summary>
/// Published by the Entity service (the supplier lifecycle owner) whenever a supplier's current warehouse
/// address changes — set during onboarding, edited directly pre-approval from the supplier portal, or applied
/// from an approved <c>WarehouseAddress</c> change request post-approval. A supplier that backs
/// <c>Warehouse</c>-fulfilment offers has a warehouse; this is where its stock is collected from.
/// Ordering projects it into a local <c>SupplierWarehouseCopy</c> read model (ADR-0008) so a
/// "Collect at warehouse" checkout can record the warehouse address on the order without querying Entity.
/// <see cref="SupplierId"/> is the supplier's Entity id — the same id <c>Offer.SupplierId</c> carries.
/// </summary>
public sealed record SupplierWarehouseChanged(
    Guid TenantId,
    Guid SupplierId,
    string SupplierName,
    string Line1,
    string? Line2,
    string City,
    string? Region,
    string Postcode,
    string CountryCode,
    // ADR-0100 (audit E7): when the publisher read this state — the warehouse address's CreatedAt (each change adds a new address row). Consumers keep the newer copy (ties apply);
    // null = a publisher older than the field: applies only to a copy that holds no AsOf yet, else it counts as oldest.
    DateTimeOffset? AsOf = null);
