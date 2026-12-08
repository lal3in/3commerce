using System.Security.Cryptography;
using System.Text;
using ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;

namespace ThreeCommerce.Ordering.Domain;

/// <summary>
/// What a shipping quote prices, built on the SERVER from the cart (ADR-0080) — never from the client: which origin each
/// shippable line leaves from and what one unit of it weighs and measures. Fulfillment packs each group into a parcel and
/// quotes it; the shopper only chooses among the rates and supplies the destination.
/// </summary>
public static class ShipmentPlan
{
    /// <summary>The group key of lines with no supplier warehouse on record: they ship from Fulfillment's default origin.</summary>
    public const string DefaultOriginKey = "default";

    /// <summary>One cart line as the plan sees it: its resolved offer (null = offerless) and its shipping unit (null = unknown).</summary>
    public sealed record Line(Guid ProductId, Guid? VariantId, int Quantity, OfferCopy? Offer, ProductVariantCopy? Unit);

    /// <summary>
    /// Group the shippable <paramref name="lines"/> by origin: a line leaves from its offer's supplier's warehouse
    /// (<see cref="SupplierWarehouseCopy"/>, the address Entity projects — Warehouse and Dropship lines alike), else from
    /// the default origin. Groups are ordered by key so the same cart always produces the same request.
    /// </summary>
    public static IReadOnlyList<ShipmentGroup> Groups(
        IEnumerable<Line> lines, IReadOnlyDictionary<Guid, SupplierWarehouseCopy> warehouses)
    {
        return lines
            .Where(l => l.Quantity > 0)
            .GroupBy(l => l.Offer is { } offer && warehouses.ContainsKey(offer.SupplierId)
                ? offer.SupplierId.ToString("N")
                : DefaultOriginKey)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g =>
            {
                var origin = g.Key == DefaultOriginKey ? null : Address(warehouses[Guid.ParseExact(g.Key, "N")]);
                var items = g
                    .Select(l => new ShipmentItem(
                        l.ProductId, l.VariantId, l.Quantity,
                        l.Unit?.ShipWeightGrams, l.Unit?.ShipLengthMm, l.Unit?.ShipWidthMm, l.Unit?.ShipHeightMm))
                    .ToList();
                return new ShipmentGroup(g.Key, origin, items);
            })
            .ToList();
    }

    private static ShippingAddressContract Address(SupplierWarehouseCopy warehouse) =>
        new(warehouse.Name, warehouse.Line1, warehouse.City, warehouse.Postcode, warehouse.CountryCode.Trim().ToUpperInvariant());
}

/// <summary>
/// The signature of a cart's CONTENTS (ADR-0080): which products/variants in which quantities — exactly what the
/// server-built parcels depend on. A shipping quote is recorded with it, and checkout charges the quote only while the
/// cart still has the same signature: adding a unit after quoting would otherwise ship a heavier parcel at the lighter
/// rate. Prices, titles and line order do not count; duplicate lines are merged. Lower-case hex SHA-256.
/// </summary>
public static class ShippingCartSignature
{
    public static string Of(IEnumerable<(Guid ProductId, Guid? VariantId, int Quantity)> lines)
    {
        var canonical = lines
            .GroupBy(l => (l.ProductId, Variant: l.VariantId is { } v && v != Guid.Empty ? v : (Guid?)null))
            .Select(g => (g.Key.ProductId, g.Key.Variant, Quantity: g.Sum(l => l.Quantity)))
            .Where(l => l.Quantity > 0)
            .Select(l => $"{l.ProductId:N}:{(l.Variant is { } variant ? variant.ToString("N") : "-")}:{l.Quantity}")
            .Order(StringComparer.Ordinal);
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', canonical)));
        return Convert.ToHexStringLower(bytes);
    }

    public static string Of(IEnumerable<CartItem> items) =>
        Of(items.Select(i => (i.ProductId, i.VariantId, i.Quantity)));
}
