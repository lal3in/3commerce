namespace ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;

/// <summary>
/// Request/response (ADR-0080): Ordering asks Fulfillment to quote — and RECORD — shipping for a cart. The parcels and
/// origins are built by Ordering from the cart on the server (each line's offer → its supplier's warehouse, each unit's
/// shipping dimensions from the catalogue), never taken from the client: a shopper chooses only among the returned
/// rates, and the destination is their address. Fulfillment packs each <see cref="ShipmentGroup"/> into one parcel,
/// quotes every group from its origin, and offers a service only when EVERY group can ship it (the amounts summed).
/// Each offered rate is recorded with <paramref name="CartSignature"/>, so checkout charges it only for the same cart
/// contents (ADR-0071 recorded quotes). Answered by <see cref="ShippingQuotesResult"/>.
/// </summary>
public record QuoteShipping(
    Guid TenantId,
    Guid StorefrontId,
    ShippingAddressContract Destination,
    string Currency,
    string CartSignature,
    IReadOnlyList<ShipmentGroup> Groups,
    string? Service = null);

/// <summary>A postal address as a carrier rates it. <c>Country</c> is ISO 3166-1 alpha-2.</summary>
public record ShippingAddressContract(string Name, string Line1, string City, string Postcode, string Country);

/// <summary>
/// The cart lines that ship from one origin (ADR-0080). <c>Origin</c> null = Fulfillment's configured default origin
/// (a line with no supplier warehouse on record). <c>OriginKey</c> names the group (the supplier id, or "default").
/// </summary>
public record ShipmentGroup(string OriginKey, ShippingAddressContract? Origin, IReadOnlyList<ShipmentItem> Items);

/// <summary>
/// <c>Quantity</c> units of one product/variant. The dimensions are ONE shipping unit's (package, else item); null =
/// unknown, packed as Fulfillment's default parcel.
/// </summary>
public record ShipmentItem(
    Guid ProductId, Guid? VariantId, int Quantity, int? WeightGrams, int? LengthMm, int? WidthMm, int? HeightMm);

/// <summary>
/// Fulfillment's answer to <see cref="QuoteShipping"/> (ADR-0080): the recorded rates (each with the <c>QuoteId</c>
/// checkout is sent), when they expire, and the parcel each origin group was packed into — reported so the shopper
/// (and tests) can see what was priced.
/// </summary>
public record ShippingQuotesResult(
    IReadOnlyList<RecordedShippingRate> Rates, DateTimeOffset ExpiresAt, IReadOnlyList<PackedShipment> Shipments);

/// <summary>One recorded rate. <c>AmountMinor</c> is in <c>Currency</c>'s minor units, summed over every origin group.</summary>
public record RecordedShippingRate(
    Guid QuoteId, string Carrier, string Service, string ServiceName, long AmountMinor, string Currency, int EstimatedDays);

/// <summary>The parcel one origin group was packed into (grams / millimetres).</summary>
public record PackedShipment(
    string OriginKey, string OriginCountry, string OriginPostcode, int WeightGrams, int LengthMm, int WidthMm, int HeightMm);
