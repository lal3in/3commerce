namespace ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;

/// <summary>
/// Request/response (ADR-0071): checkout asks Fulfillment for a shipping quote it persisted when the shopper asked for
/// rates, so the shipping charge comes from Fulfillment's record and never from an amount the client sent. Answered by
/// <see cref="ShippingQuoteResolution"/>; a quote that does not exist or belongs to another tenant answers
/// <c>Found = false</c>. Checkout itself decides whether the quote fits the order (storefront, currency, destination,
/// expiry) — Fulfillment only reports what it quoted.
/// </summary>
public record ResolveShippingQuote(Guid QuoteId, Guid TenantId);

/// <summary>
/// What Fulfillment quoted for <see cref="ResolveShippingQuote.QuoteId"/> (ADR-0071). <c>AmountMinor</c> is in
/// <c>Currency</c>'s minor units (ISO 4217 exponent) — the carrier's own currency, never converted.
/// <c>DestinationCountry</c> is ISO 3166-1 alpha-2, upper-case; <c>DestinationPostcode</c> as entered, trimmed.
/// <c>CartSignature</c> (ADR-0080) ties the quote to the cart contents whose parcels were priced.
/// </summary>
public record ShippingQuoteResolution(
    Guid QuoteId,
    bool Found,
    Guid? StorefrontId = null,
    string? Carrier = null,
    string? Service = null,
    string? ServiceName = null,
    long AmountMinor = 0,
    string? Currency = null,
    string? DestinationCountry = null,
    string? DestinationPostcode = null,
    DateTimeOffset ExpiresAt = default,
    // ADR-0080 (appended): the signature of the cart contents the quote was asked for (Ordering's
    // ShippingCartSignature) — null for a quote recorded without one. Checkout charges the quote only for the same cart.
    string? CartSignature = null);
