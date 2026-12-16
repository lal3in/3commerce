namespace ThreeCommerce.Support.Domain;

/// <summary>
/// Local read copy of a confirmed order (lines + prices), fed by OrderConfirmed events
/// (ADR-0008). Lets Support compute refund amounts server-side from the order itself,
/// so the customer selects lines rather than sending a trusted amount (BL-8).
/// </summary>
public class OrderSnapshot
{
    public Guid OrderId { get; init; }
    public required string Email { get; init; }

    /// <summary>
    /// The Identity user who placed the order (<c>OrderConfirmed.UserId</c>) — the ONLY caller the order-scoped customer
    /// endpoints serve (ADR-0018 amendment 2026-11-27): lines, RMA, the order's tickets. <c>null</c> for a guest order
    /// and for a snapshot projected before the field existed and not yet backfilled
    /// (<c>order-confirmed-backfill support-order-owner</c>); either way the customer endpoints fail CLOSED (404).
    /// Settable only so a re-delivered event can fill a missing owner; never changed once set.
    /// </summary>
    public Guid? UserId { get; set; }

    /// <summary>
    /// The tenant the order belongs to (<c>OrderConfirmed.TenantId</c>, ADR-0028) — what binds the admin RMA surface to the
    /// acting tenant and what an RMA refund names on <c>RefundRequested.TenantId</c> (audit D3, ADR-0093). <c>null</c> on a
    /// snapshot projected before the field existed and not yet backfilled (<c>order-confirmed-backfill support-order-owner</c>
    /// re-sends the event, which fills it): such an order is treated as the host default tenant's, and its refund goes out
    /// without a tenant (Payments then matches by order alone, as before). Settable only so a re-delivered event can fill
    /// it; never changed once set.
    /// </summary>
    public Guid? TenantId { get; set; }

    /// <summary>
    /// What the shopper was actually charged for this order (items − discount + shipping + tax). It is
    /// the CEILING on everything an RMA can ever give back: the sum of a discounted order's listed line
    /// values exceeds it, so refunds are capped here (rma_disc).
    /// </summary>
    public long GrossMinor { get; init; }
    public required string Currency { get; init; }

    /// <summary>
    /// Whether the order's prices CONTAIN the tax (<c>OrderConfirmed.TaxInclusive</c>, ADR-0038): AU GST / EU VAT. On a
    /// tax-EXCLUSIVE store (US/CA sales tax) the tax was added on top of every line, so a return gives it back on top of
    /// the line's value too (ADR-0077). Meaningful only for lines whose <see cref="OrderSnapshotLine.TaxMinor"/> is known.
    /// </summary>
    public bool TaxInclusive { get; init; }

    public List<OrderSnapshotLine> Lines { get; init; } = [];

    /// <summary>What <paramref name="quantity"/> units of <paramref name="line"/> give back, given what earlier requests
    /// already claimed of that line (see <see cref="OrderSnapshotLine.Refund"/>).</summary>
    public LineRefund Refund(OrderSnapshotLine line, int quantity, LineClaim claimed = default) =>
        line.Refund(quantity, TaxInclusive, claimed);
}

/// <summary>
/// What earlier, non-denied RMA requests already claimed of one order line: units, and the discount and tax those units
/// carried. The units that CLOSE a line take whatever discount and tax is left, so a line returned in parts gives back
/// exactly its whole value (no minor unit lost to rounding, ADR-0077).
/// </summary>
public readonly record struct LineClaim(int Quantity, long DiscountMinor, long TaxMinor);

/// <summary>
/// The money <see cref="Quantity"/> returned units of a line give back. <see cref="ValueMinor"/> is the refund basis:
/// the listed value less <see cref="DiscountMinor"/>, plus <see cref="TaxMinor"/> when the store ADDED the tax (exclusive).
/// <see cref="TaxMinor"/> is the tax inside that value in either regime; <c>null</c> when the order's tax facts were not
/// recorded on the snapshot (projected before ADR-0077) — such a line refunds its pre-tax value, as before.
/// </summary>
public readonly record struct LineRefund(int Quantity, long DiscountMinor, long? TaxMinor, long ValueMinor)
{
    public static LineRefund None => new(0, 0, null, 0);
}

public class OrderSnapshotLine
{
    public Guid Id { get; init; }
    public Guid OrderId { get; init; }

    /// <summary>
    /// Ordering's id for this order line (<c>OrderLineInfo.LineId</c>, ADR-0063 P5) — what a refund's line attribution
    /// names so a credit note can credit exactly this line. <see cref="Guid.Empty"/> on snapshots projected before P5
    /// (not backfilled, D18): their refunds then go out amount-only.
    /// </summary>
    public Guid OrderLineId { get; init; }

    public Guid ProductId { get; init; }
    public required string Title { get; init; }

    /// <summary>The LISTED per-unit price. On its own it is NOT a refund basis — see
    /// <see cref="DiscountMinor"/>.</summary>
    public long UnitPriceMinor { get; init; }

    /// <summary>
    /// This line's whole allocated share of the order's discount (promotion + storefront-wide), carried
    /// on <c>OrderLineInfo</c>. The line's real selling value — and so the money a return gives back —
    /// is <c>UnitPriceMinor × Quantity − DiscountMinor</c> (rma_disc).
    /// <para>
    /// Snapshots projected before this field existed hold 0, so their refunds fall back to the list
    /// price exactly as before; <see cref="OrderSnapshot.GrossMinor"/> is what keeps that safe.
    /// </para>
    /// </summary>
    public long DiscountMinor { get; init; }

    public int Quantity { get; init; }

    /// <summary>
    /// The tax recorded on this whole line (<c>OrderLineInfo.TaxMinor</c>, ADR-0063 P1): inside the line's value on an
    /// inclusive store, added on top of it on an exclusive one. <c>null</c> = the order's tax facts are unknown — a
    /// snapshot projected before ADR-0077, or an event from before P5 — and such a line refunds its pre-tax value.
    /// </summary>
    public long? TaxMinor { get; init; }

    /// <summary>
    /// What <paramref name="quantity"/> more units of this line give back (rma_disc, ADR-0077): their share of the listed
    /// value less the SAME share of the line's discount, plus — on a tax-exclusive store — the same share of the tax that
    /// was added on top. Shares are pro-rated over the line's units; the units that close the line (all that
    /// <paramref name="claimed"/> left) take the remaining discount and tax instead, so a line returned in parts gives back
    /// exactly what it was sold for.
    /// </summary>
    public LineRefund Refund(int quantity, bool taxInclusive, LineClaim claimed = default)
    {
        var remaining = Math.Max(0, Quantity - claimed.Quantity);
        var qty = Math.Clamp(quantity, 0, remaining);
        if (qty == 0)
        {
            return LineRefund.None;
        }

        var closesLine = qty == remaining;
        var discount = closesLine ? Math.Max(0, DiscountMinor - claimed.DiscountMinor) : Share(DiscountMinor, qty);
        long? tax = TaxMinor is { } lineTax
            ? (closesLine ? Math.Max(0, lineTax - claimed.TaxMinor) : Share(lineTax, qty))
            : null;
        var net = Math.Max(0, (UnitPriceMinor * qty) - discount);
        var value = taxInclusive ? net : net + (tax ?? 0);
        return new LineRefund(qty, discount, tax, value);
    }

    /// <summary>The refundable value of <paramref name="quantity"/> units with nothing claimed before — see <see cref="Refund"/>.</summary>
    public long RefundableMinor(int quantity, bool taxInclusive) => Refund(quantity, taxInclusive).ValueMinor;

    private long Share(long wholeLine, int qty) =>
        (long)Math.Round((decimal)wholeLine * qty / Quantity, MidpointRounding.AwayFromZero);
}
