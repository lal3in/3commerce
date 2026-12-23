namespace ThreeCommerce.BuildingBlocks.Contracts.Catalog;

/// <summary>
/// Published on every product create/update (price changes included — no separate
/// ProductPriceChanged in v1). Feeds other services' local read copies (ADR-0008).
/// </summary>
public record ProductUpserted(
    Guid ProductId,
    string Slug,
    string Title,
    long MinPriceMinor,
    string Currency,
    string? ImageUrl,
    IReadOnlyList<ProductVariantUpserted> Variants,
    // Per-destination ship rules (ISO-2 country or '*' whole-world default). Optional/back-compatible:
    // null means the publisher predates the field — consumers treat it as "no per-country overrides".
    IReadOnlyList<ProductShipRuleContract>? ShipRules = null,
    // ADR-0100 (audit E7): when the publisher read this state — the product's UpdatedAt. Consumers keep the newer copy (ties apply);
    // null = a publisher older than the field: applies only to a copy that holds no AsOf yet, else it counts as oldest.
    DateTimeOffset? AsOf = null);

// Per-product, per-destination tax/shipping override projected into consuming services (ADR-0008).
public record ProductShipRuleContract(string CountryCode, bool ChargeDestinationTax, bool ShippingCovered);

public record ProductVariantUpserted(
    Guid VariantId,
    string Sku,
    long PriceMinor,
    string Currency,
    int StockQuantity,
    // Tenant-authored explicit prices per currency (no FX). Optional/back-compatible: null or empty
    // means only the base PriceMinor/Currency applies. Consumers price by the storefront currency.
    IReadOnlyList<VariantCurrencyPrice>? Prices = null,
    // The shipping unit (ADR-0080, appended): ONE unit as it is shipped — the variant's package (boxed) dimensions, else
    // its item dimensions, per field. Null = not entered; the shipping quote then uses Fulfillment's default parcel for
    // the unit. Ordering builds the parcel of a shipping quote from these, never from the client.
    int? ShipWeightGrams = null,
    int? ShipLengthMm = null,
    int? ShipWidthMm = null,
    int? ShipHeightMm = null);

public record VariantCurrencyPrice(string Currency, long PriceMinor);
