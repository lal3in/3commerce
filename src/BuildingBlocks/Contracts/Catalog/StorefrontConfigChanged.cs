namespace ThreeCommerce.BuildingBlocks.Contracts.Catalog;

/// <summary>
/// Published whenever a storefront's shopper-facing commerce config changes (create/update/lifecycle).
/// Other services keep a local read copy (ADR-0008) — e.g. Ordering resolves the tax rate to charge by
/// the cart's currency. TaxRateBasisPoints is the tenant-set rate (1000 = 10%); IsLive = Active/Preview.
/// </summary>
public record StorefrontConfigChanged(
    Guid StorefrontId,
    Guid TenantId,
    string Name,
    string Currency,
    int TaxRateBasisPoints,
    bool IsLive,
    // ADR-0038: inclusive regimes (AuGst/EuVat) — the tenant's shelf price already CONTAINS the tax
    // (checkout extracts it informationally); exclusive regimes add it. Optional → back-compatible.
    bool TaxInclusive = false,
    // Per-storefront ledger accounts (phase 2). Payments keeps a local copy so a sale posts revenue/tax
    // to the storefront's own accounts. Empty → the consumer keeps its current codes. Back-compatible.
    string ReceivableAccountCode = "",
    string RevenueAccountCode = "",
    string TaxAccountCode = "",
    // Per-storefront shipping-income account (income.shipping fallback when absent). Back-compatible.
    string ShippingAccountCode = "",
    // Ship-to allowlist (ISO 3166-1 alpha-2). Empty = ships worldwide; non-empty = checkout rejects a
    // ship-to country not in the list. A concrete array (not IReadOnlyList) so MassTransit's serializer
    // materializes it on the consumer; optional → back-compatible with older publishers/consumers.
    string[]? ShipToCountries = null,
    // Storefront-wide discount in basis points (0–10000; 0 = none). Deducted from the items' subtotal only
    // at checkout (not shipping, not tax), applied after offer/catalog pricing. Optional → back-compatible.
    int DiscountBps = 0,
    // ADR-0063 P2: where the storefront's sales are taxed — ISO 3166-1 alpha-2 country with an optional
    // ISO 3166-2 subdivision ("AU", "US-CA") — and the key of the seller establishment (Entity) it sells
    // from. "" = not configured. Optional → an older message without them projects with "" (back-compatible).
    string TaxJurisdiction = "",
    string SellerEstablishmentKey = "",
    // ADR-0083 (audit B4): who may see and buy from the store — Catalog's StorefrontVisibility as a number (1 Private,
    // 2 Password, 3 InviteOnly, 4 Public). NULL = a publisher older than the field: consumers must treat the store as
    // not public (fail closed) until a newer message arrives.
    int? Visibility = null,
    // ADR-0083: the store is in Preview (IsLive covers Active AND Preview) — open only to an operator's preview token.
    bool IsPreview = false,
    // ADR-0083: the version a password access token must carry (a hash of the stored password hash; "" = no password).
    string? AccessVersion = null,
    // When Catalog read this snapshot (the store's UpdatedAt). A consumer keeps the newer copy (ties apply); null = an
    // older publisher: it applies only to a copy that holds no AsOf yet, else it counts as oldest (ADR-0100).
    DateTimeOffset? AsOf = null);
