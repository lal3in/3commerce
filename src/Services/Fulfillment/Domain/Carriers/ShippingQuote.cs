namespace ThreeCommerce.Fulfillment.Domain.Carriers;

/// <summary>
/// One carrier rate as Fulfillment quoted it to a shopper (ADR-0071). Persisted on every <c>POST /shipping/quote</c> so
/// checkout can charge shipping from THIS record — looked up by <see cref="Id"/> — instead of an amount the client
/// posts. The amount is in <see cref="Currency"/> exactly as the carrier quoted it; nothing converts it.
/// Rows are short-lived: they are useless after <see cref="ExpiresAt"/> and pruned a day later.
/// </summary>
public sealed class ShippingQuote
{
    public Guid Id { get; init; }
    public Guid TenantId { get; init; }

    /// <summary>The storefront the quote was asked for (null = none resolved; checkout then refuses it).</summary>
    public Guid? StorefrontId { get; init; }

    public CarrierCode Carrier { get; init; }
    public string Service { get; init; } = string.Empty;
    public string ServiceName { get; init; } = string.Empty;
    public long AmountMinor { get; init; }

    /// <summary>ISO 4217 code of <see cref="AmountMinor"/> — the carrier's currency.</summary>
    public string Currency { get; init; } = string.Empty;

    public int EstimatedDays { get; init; }

    /// <summary>ISO 3166-1 alpha-2, upper-case — checkout refuses the quote for any other ship-to country.</summary>
    public string DestinationCountry { get; init; } = string.Empty;

    /// <summary>As entered, trimmed — checkout refuses the quote for any other ship-to postcode.</summary>
    public string DestinationPostcode { get; init; } = string.Empty;

    /// <summary>
    /// The signature of the cart contents whose server-built parcels were priced (ADR-0080) — checkout charges the quote
    /// only for a cart with the same signature. Null = recorded without a cart (never chargeable).
    /// </summary>
    public string? CartSignature { get; init; }

    /// <summary>The total weight (grams) of the parcels this quote priced (ADR-0080) — for support and audit.</summary>
    public int? ParcelWeightGrams { get; init; }

    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset ExpiresAt { get; init; }

    private ShippingQuote() { }

    public static ShippingQuote From(
        Guid tenantId, Guid? storefrontId, CarrierRate rate, ShipAddress destination, DateTimeOffset now, DateTimeOffset expiresAt,
        string? cartSignature = null, int? parcelWeightGrams = null)
    {
        if (rate.AmountMinor < 0)
        {
            throw new FulfillmentRuleException("A shipping quote cannot be negative.");
        }

        return new ShippingQuote
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            StorefrontId = storefrontId,
            Carrier = rate.Carrier,
            Service = rate.Service,
            ServiceName = rate.ServiceName,
            AmountMinor = rate.AmountMinor,
            Currency = rate.Currency.Trim().ToUpperInvariant(),
            EstimatedDays = rate.EstimatedDays,
            DestinationCountry = destination.Country.Trim().ToUpperInvariant(),
            DestinationPostcode = destination.Postcode.Trim(),
            CartSignature = string.IsNullOrWhiteSpace(cartSignature) ? null : cartSignature.Trim(),
            ParcelWeightGrams = parcelWeightGrams,
            CreatedAt = now,
            ExpiresAt = expiresAt,
        };
    }
}
