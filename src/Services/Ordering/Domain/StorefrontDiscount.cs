namespace ThreeCommerce.Ordering.Domain;

/// <summary>
/// The storefront-wide discount (rev_disc) in INTEGER arithmetic (AGENTS.md: money is integer minor units, never
/// floating point; audit F10). One rule for checkout, the cart preview and <see cref="PricingEngine"/>.
/// </summary>
public static class StorefrontDiscount
{
    /// <summary>
    /// <paramref name="subtotalMinor"/> × <paramref name="basisPoints"/> / 10 000, rounded half away from zero — the
    /// same figure the old <c>Math.Round(subtotal * bps / 10000.0, AwayFromZero)</c> gave, without the double. 0 when
    /// either input is not positive (a discount is never negative). Exact while subtotal × bps fits a long, i.e. for any
    /// subtotal up to ~9.2 × 10^14 minor units at 100 %.
    /// </summary>
    public static long MinorFor(long subtotalMinor, int basisPoints) =>
        subtotalMinor > 0 && basisPoints > 0
            ? checked((subtotalMinor * basisPoints) + 5_000) / 10_000
            : 0L;
}
