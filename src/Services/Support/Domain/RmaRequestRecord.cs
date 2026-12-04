namespace ThreeCommerce.Support.Domain;

/// <summary>
/// Customer-facing record of a refund/return request, persisted synchronously when the customer
/// submits it (the RMA saga — <c>RmaState</c> — owns the lifecycle <em>state</em>, correlated by the
/// same id). Holds the per-line quantities so the storefront can (a) show the customer their request
/// with its live status and (b) subtract already-requested units from what's still refundable.
/// </summary>
public class RmaRequestRecord
{
    public Guid Id { get; init; } // == RMA saga CorrelationId
    public Guid OrderId { get; init; }
    public required string Email { get; init; }
    public required string Reason { get; init; }
    public long AmountMinor { get; init; }
    public required string Currency { get; init; }
    public DateTimeOffset CreatedAt { get; init; }
    public List<RmaRequestLine> Lines { get; init; } = [];
}

public class RmaRequestLine
{
    public Guid Id { get; init; }
    public Guid RmaId { get; init; }

    /// <summary>The order line these units come from (<see cref="OrderSnapshotLine.OrderLineId"/>, ADR-0063 P5);
    /// <see cref="Guid.Empty"/> when the snapshot predates it.</summary>
    public Guid OrderLineId { get; init; }

    public Guid ProductId { get; init; }
    public required string Title { get; init; }
    public int Quantity { get; init; }
    public long UnitPriceMinor { get; init; }

    /// <summary>
    /// The share of the order's discount carried by the returned units, so the recorded lines explain
    /// the request's amount: <c>Σ (UnitPriceMinor × Quantity − DiscountMinor)</c> is what was asked for,
    /// before the order-level gross cap (rma_disc). Zero on pre-rma_disc orders and on undiscounted ones.
    /// </summary>
    public long DiscountMinor { get; init; }

    /// <summary>
    /// The tax these units carried (ADR-0077): their share of the order line's recorded tax — inside the value on an
    /// inclusive store, added to it on an exclusive one (<see cref="TaxInclusive"/>). <c>null</c> when the snapshot did
    /// not know the order's tax facts (the request then refunds the pre-tax value, and Payments pro-rates the tax).
    /// </summary>
    public long? TaxMinor { get; init; }

    /// <summary>Whether the order's prices contained the tax (<see cref="OrderSnapshot.TaxInclusive"/>).</summary>
    public bool TaxInclusive { get; init; }

    /// <summary>What these units are worth back to the shopper — the number the refund is built from: the discounted
    /// value, plus the added tax on a tax-exclusive store.</summary>
    public long RefundableMinor() =>
        Math.Max(0, (UnitPriceMinor * Quantity) - DiscountMinor) + (TaxInclusive ? 0 : TaxMinor ?? 0);
}
