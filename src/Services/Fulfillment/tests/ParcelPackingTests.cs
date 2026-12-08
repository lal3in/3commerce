using ThreeCommerce.Fulfillment.Domain.Carriers;

namespace ThreeCommerce.Fulfillment.Tests;

/// <summary>
/// The packing rule of a server-built shipping quote (ADR-0080): weights add up, the box is the largest unit's sides
/// (turned longest-first), grown in height until the units' volume fits, and an unknown field is the default parcel's.
/// </summary>
public class ParcelPackingTests
{
    private static readonly Parcel Default = new(500, 200, 150, 100);

    [Fact]
    public void One_unit_is_its_own_box_turned_longest_side_first()
    {
        var parcel = ParcelPacking.Pack([new(1, 1_200, 100, 300, 200)], Default);
        Assert.Equal(new Parcel(1_200, 300, 200, 100), parcel);
    }

    [Fact]
    public void Quantities_add_their_weight_and_stack_on_the_base()
    {
        // 3 × (300 × 200 × 100): 18 L on a 300 × 200 base is 300 mm high.
        var parcel = ParcelPacking.Pack([new(3, 1_200, 300, 200, 100)], Default);
        Assert.Equal(new Parcel(3_600, 300, 200, 300), parcel);
    }

    [Fact]
    public void Different_units_take_the_largest_of_each_side()
    {
        // 400 × 100 × 50 (2 L) and 250 × 250 × 80 (5 L): base 400 × 250, 7 L → 70 mm, but never below the 80 mm unit.
        var parcel = ParcelPacking.Pack([new(1, 300, 400, 100, 50), new(1, 700, 80, 250, 250)], Default);
        Assert.Equal(new Parcel(1_000, 400, 250, 80), parcel);
    }

    [Fact]
    public void Unknown_dimensions_and_weight_are_the_default_parcels()
    {
        var parcel = ParcelPacking.Pack([new(2, null, null, null, null), new(1, 0, 0, -1, 50)], Default);
        // Weights 2 × 500 + 500; sides of all three units: 200 × 150 × 100 (twice) and 200 × 150 × 50.
        Assert.Equal(1_500, parcel.WeightGrams);
        Assert.Equal((200, 150), (parcel.LengthMm, parcel.WidthMm));
        // 2 × 3 L + 1.5 L = 7.5 L on a 200 × 150 base → 250 mm.
        Assert.Equal(250, parcel.HeightMm);
    }

    [Fact]
    public void A_tiny_unit_never_shrinks_the_parcel_below_what_the_cart_holds()
    {
        var parcel = ParcelPacking.Pack([new(10, 2_000, 400, 300, 200), new(1, 1, 1, 1, 1)], Default);
        Assert.Equal(20_001, parcel.WeightGrams);
        Assert.True(parcel.HeightMm >= 2_000); // 10 × 24 L on a 400 × 300 base
    }

    [Fact]
    public void No_units_is_the_default_parcel() =>
        Assert.Equal(Default, ParcelPacking.Pack([new(0, 1, 1, 1, 1)], Default));
}
