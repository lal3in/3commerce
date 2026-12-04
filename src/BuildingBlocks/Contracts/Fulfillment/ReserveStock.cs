namespace ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;

/// <summary>
/// Request/response (ADR-0078): checkout asks Fulfillment, the single stock owner (ADR-0028), to hold warehouse stock
/// for an order BEFORE the order is recorded and the card is charged. All or nothing: either every line is held in
/// full, or nothing is held and <see cref="StockReservationResult.Shortages"/> says what is missing. Only
/// <c>FulfilmentType.Warehouse</c> lines are sent — dropship, digital and service lines hold no stock. The hold lasts
/// until <paramref name="ExpiresAt"/> (the checkout's payment window plus a grace); it is released earlier on
/// <c>OrderCancelled</c> or <see cref="ReleaseStock"/>, and consumed when the order is confirmed. Idempotent per
/// <paramref name="OrderId"/>: asking again answers from the reservation already recorded.
/// </summary>
public record ReserveStock(Guid OrderId, Guid TenantId, IReadOnlyList<StockLine> Lines, DateTimeOffset ExpiresAt);

/// <summary>A (product, variant) quantity to hold; <c>VariantId</c> is null for a single-SKU product.</summary>
public record StockLine(Guid ProductId, Guid? VariantId, int Quantity);

/// <summary>
/// Fulfillment's answer to <see cref="ReserveStock"/> (ADR-0078). <c>Reserved</c> = every line is held. Otherwise
/// nothing is held: <c>Shortages</c> lists each line that could not be met (empty when the order's stock was already
/// released — a checkout that was abandoned or timed out cannot be reserved again).
/// </summary>
public record StockReservationResult(Guid OrderId, bool Reserved, IReadOnlyList<StockShortage> Shortages);

/// <summary>A line that stock cannot cover: <c>Requested</c> units asked, <c>Available</c> units sellable (≥ 0).</summary>
public record StockShortage(Guid ProductId, Guid? VariantId, int Requested, int Available);

/// <summary>
/// Release an order's stock hold (ADR-0078) when checkout gives up on it BEFORE the order was recorded — Fulfillment
/// did not answer in time, or the commit lost a race. Recorded checkouts release through <c>OrderCancelled</c> instead.
/// Releasing an order with no hold yet leaves a tombstone, so a <see cref="ReserveStock"/> that arrives later is
/// refused rather than holding stock nobody will ever buy. Idempotent.
/// </summary>
public record ReleaseStock(Guid OrderId, Guid TenantId, string Reason);

/// <summary>
/// A confirmed (paid) order whose warehouse lines stock can no longer fully cover (ADR-0078): its hold expired, or stock
/// on hand was corrected below what was held. Fulfillment never ships a short order — it puts the order on an
/// Inventory hold (<paramref name="HoldId"/>) until an operator restocks and releases it. <c>Lines</c> lists each
/// short line with what is still sellable. For alerting (audit WP C3) and the operator's hold queue.
/// </summary>
public record OrderStockShortfall(
    Guid OrderId, Guid TenantId, Guid HoldId, IReadOnlyList<StockShortage> Lines, DateTimeOffset OccurredAt);
