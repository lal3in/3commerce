namespace ThreeCommerce.Fulfillment.Domain.Carriers;

/// <summary>
/// The packing rule for a shipping quote (ADR-0080): the units of one origin group go into ONE parcel.
/// <list type="bullet">
/// <item><b>Weight</b> = Σ unit weight × quantity.</item>
/// <item><b>Box</b>: each unit's sides are sorted longest-first (a box can be turned), and the parcel takes the largest
/// longest side, the largest middle side and the largest shortest side over all units — the smallest box any single
/// unit fits in. When the units' total volume does not fit that box, its height grows until it does (units stacked on
/// the base). A carrier rates real parcels on weight and dimensions, so neither can shrink below what the cart holds.</item>
/// <item>A unit with no (or a non-positive) dimension or weight is packed as the configured <b>default parcel</b>
/// (<c>Shipping:DefaultParcel:*</c>) for that field, the same default an unmapped parcel always got (mt4_11).</item>
/// </list>
/// Deliberately simple: no bin-packing, no carrier box catalogue and no splitting into several parcels.
/// </summary>
public static class ParcelPacking
{
    /// <summary>One cart line: <paramref name="Quantity"/> units of the given shipping unit (null fields = unknown).</summary>
    public sealed record Unit(int Quantity, int? WeightGrams, int? LengthMm, int? WidthMm, int? HeightMm);

    public static Parcel Pack(IEnumerable<Unit> units, Parcel defaultUnit)
    {
        long weight = 0;
        long volume = 0;
        int longest = 0, middle = 0, shortest = 0;
        var any = false;
        foreach (var unit in units)
        {
            if (unit.Quantity <= 0)
            {
                continue;
            }

            any = true;
            var unitWeight = Positive(unit.WeightGrams) ?? defaultUnit.WeightGrams;
            int[] sides =
            [
                Positive(unit.LengthMm) ?? defaultUnit.LengthMm,
                Positive(unit.WidthMm) ?? defaultUnit.WidthMm,
                Positive(unit.HeightMm) ?? defaultUnit.HeightMm,
            ];
            Array.Sort(sides);
            weight += (long)unitWeight * unit.Quantity;
            volume += (long)sides[0] * sides[1] * sides[2] * unit.Quantity;
            longest = Math.Max(longest, sides[2]);
            middle = Math.Max(middle, sides[1]);
            shortest = Math.Max(shortest, sides[0]);
        }

        if (!any)
        {
            return defaultUnit;
        }

        // Stack on the base (longest × middle) until the total volume fits.
        var baseArea = (long)longest * middle;
        var height = Math.Max(shortest, (int)Math.Min(int.MaxValue, (volume + baseArea - 1) / baseArea));
        return new Parcel((int)Math.Min(int.MaxValue, weight), longest, middle, height);
    }

    private static int? Positive(int? value) => value > 0 ? value : null;
}
