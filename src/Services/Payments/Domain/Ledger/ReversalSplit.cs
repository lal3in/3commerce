namespace ThreeCommerce.Payments.Domain.Ledger;

/// <summary>
/// How much of a reversal (a refund, or the chargeback of what is still standing) is tax and how much is shipping income —
/// the rest is product revenue (ADR-0077, audit money F12 / F3). Pure.
/// <list type="bullet">
/// <item><b>Attributed</b> — the refund names its order lines and its shipping (<c>RefundRequested.Lines</c> +
/// <c>ShippingMinor</c>, an RMA): shipping = the named shipping, tax = Σ the named lines' tax (<c>RefundLine.TaxMinor</c>).
/// The credit note is built from the same lines, so the ledger and the credit note agree. A named shipping amount's own
/// tax is not on the request (nothing names shipping yet), so that part alone is pro-rated on the payment.</item>
/// <item><b>Amount-only</b> (an admin goodwill refund, a request from before ADR-0063 P5, or lines whose tax is not
/// known): tax and shipping are pro-rated on the amount over the payment's gross (banker's rounding), as before. Lines
/// without tax still pin the shipping to what they name.</item>
/// <item><b>Final</b> — the reversal that completes the payment (its refunds reach the gross, or a chargeback of the rest):
/// it takes whatever tax and shipping is still standing, read from the payment's earlier reversals, so a payment refunded
/// in parts nets its tax and shipping accounts to exactly zero (no minor unit of drift).</item>
/// </list>
/// Every result is clamped to what is still standing and to the amount itself, so a reversal can never take back more tax
/// or shipping than the sale booked, nor make the product-revenue part negative.
/// </summary>
public static class ReversalSplit
{
    /// <summary>The tax and shipping-income parts of a reversal of <c>amount</c>.</summary>
    public readonly record struct Parts(long TaxMinor, long ShippingMinor);

    /// <summary>What a payment's earlier reversals already took back.</summary>
    public readonly record struct Reversed(long TaxMinor, long ShippingMinor)
    {
        public static Reversed Nothing => new(0, 0);
    }

    /// <param name="paymentGrossMinor">The payment's gross (<see cref="Payment.AmountMinor"/>).</param>
    /// <param name="paymentTaxMinor">The tax the sale booked (<see cref="Payment.TaxMinor"/>).</param>
    /// <param name="paymentShippingMinor">The shipping income the sale booked (<see cref="Payment.ShippingMinor"/>).</param>
    /// <param name="amountMinor">The amount reversed now.</param>
    /// <param name="lineTaxMinor">Σ the named lines' tax, or null when the refund names no lines or any line's tax is unknown.</param>
    /// <param name="attributedShippingMinor">The shipping the refund names (<c>RefundRequested.ShippingMinor</c>); null = amount-only.</param>
    /// <param name="final">This reversal completes the payment.</param>
    /// <param name="before">What earlier reversals of the payment already took back.</param>
    public static Parts For(
        long paymentGrossMinor,
        long paymentTaxMinor,
        long paymentShippingMinor,
        long amountMinor,
        long? lineTaxMinor,
        long? attributedShippingMinor,
        bool final,
        Reversed before)
    {
        if (amountMinor <= 0 || paymentGrossMinor <= 0)
        {
            return new Parts(0, 0);
        }

        var taxStanding = Math.Max(0, paymentTaxMinor - before.TaxMinor);
        var shippingStanding = Math.Max(0, paymentShippingMinor - before.ShippingMinor);

        long tax;
        long shipping;
        if (final)
        {
            tax = taxStanding;
            shipping = shippingStanding;
        }
        else if (lineTaxMinor is { } linesTax && attributedShippingMinor is { } named)
        {
            // The named shipping is a charged amount; its tax is not on the request, so only that part is pro-rated.
            var shippingTax = named > 0 ? ProRata(paymentTaxMinor, named, paymentGrossMinor) : 0;
            tax = linesTax + Math.Min(shippingTax, named);
            shipping = named - Math.Min(shippingTax, named);
        }
        else
        {
            tax = ProRata(paymentTaxMinor, amountMinor, paymentGrossMinor);
            shipping = attributedShippingMinor ?? ProRata(paymentShippingMinor, amountMinor, paymentGrossMinor);
        }

        tax = Math.Clamp(tax, 0, Math.Min(taxStanding, amountMinor));
        shipping = Math.Clamp(shipping, 0, Math.Min(shippingStanding, amountMinor - tax));
        return new Parts(tax, shipping);
    }

    private static long ProRata(long part, long amountMinor, long grossMinor) =>
        (long)Math.Round((decimal)part * amountMinor / grossMinor, MidpointRounding.ToEven);
}
