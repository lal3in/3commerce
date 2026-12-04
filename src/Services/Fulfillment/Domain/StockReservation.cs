namespace ThreeCommerce.Fulfillment.Domain;

/// <summary>Where an order's stock hold stands (ADR-0078).</summary>
public enum StockReservationStatus
{
    /// <summary>Stock is held for the order (a checkout awaiting payment, or a paid order not yet fulfilled).</summary>
    Active = 1,

    /// <summary>The hold was consumed into a sale: on-hand went down when the order was fulfilled.</summary>
    Confirmed = 2,

    /// <summary>The checkout ended without a sale (cancelled, refused, abandoned) and the stock went back.</summary>
    Released = 3,

    /// <summary>The hold outlived its checkout window and the expiry sweep gave the stock back.</summary>
    Expired = 4,
}

/// <summary>
/// One order's stock hold (ADR-0078). The quantities held live in the movement ledger (<c>OrderReserved</c> minus
/// releases, per inventory item) and on <see cref="InventoryItem.QuantityReserved"/>; this row is the hold's
/// lifecycle: whether it is still in force, until when, and why it ended. One row per order (unique), so reserving,
/// releasing, expiring and confirming are idempotent per order, and a release that arrives before its reservation
/// leaves a tombstone the late reservation finds. <see cref="Status"/> is an optimistic-concurrency token: the expiry
/// sweep and a confirming order can never both end the same hold.
/// </summary>
public sealed class StockReservation
{
    public Guid Id { get; init; }

    public Guid TenantId { get; init; }

    public Guid OrderId { get; init; }

    public StockReservationStatus Status { get; private set; }

    /// <summary>When the hold lapses if nothing ends it first; null once the order is paid (a paid order's hold never expires).</summary>
    public DateTimeOffset? ExpiresAt { get; private set; }

    public DateTimeOffset CreatedAt { get; init; }

    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Why the hold ended (release reason), or null while it is in force / once confirmed.</summary>
    public string? EndReason { get; private set; }

    public bool IsActive => Status == StockReservationStatus.Active;

    private StockReservation() { }

    /// <summary>A hold for a checkout that is awaiting payment, lapsing at <paramref name="expiresAt"/>.</summary>
    public static StockReservation Hold(Guid tenantId, Guid orderId, DateTimeOffset? expiresAt, DateTimeOffset now)
    {
        if (tenantId == Guid.Empty || orderId == Guid.Empty)
        {
            throw new FulfillmentRuleException("Stock reservation tenant and order are required.");
        }

        return new StockReservation
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            OrderId = orderId,
            Status = StockReservationStatus.Active,
            ExpiresAt = expiresAt,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    /// <summary>
    /// A release that found no hold (it overtook its <c>ReserveStock</c>, or the reservation was refused): recorded as
    /// already released, so the order can no longer take stock through checkout.
    /// </summary>
    public static StockReservation Tombstone(Guid tenantId, Guid orderId, string reason, DateTimeOffset now)
    {
        var tombstone = Hold(tenantId, orderId, expiresAt: null, now);
        tombstone.Status = StockReservationStatus.Released;
        tombstone.EndReason = Trim(reason);
        return tombstone;
    }

    /// <summary>The order is paid: its hold must last until it is fulfilled, so it no longer expires. Re-opens a lapsed hold.</summary>
    public void PinForPaidOrder(DateTimeOffset now)
    {
        if (Status == StockReservationStatus.Confirmed)
        {
            throw new FulfillmentRuleException("A confirmed stock reservation cannot be held again.");
        }

        Status = StockReservationStatus.Active;
        ExpiresAt = null;
        EndReason = null;
        UpdatedAt = now;
    }

    public void Confirm(DateTimeOffset now)
    {
        Status = StockReservationStatus.Confirmed;
        ExpiresAt = null;
        UpdatedAt = now;
    }

    public void Release(string reason, DateTimeOffset now) => End(StockReservationStatus.Released, reason, now);

    public void Expire(DateTimeOffset now) => End(StockReservationStatus.Expired, "expired", now);

    private void End(StockReservationStatus status, string reason, DateTimeOffset now)
    {
        if (Status != StockReservationStatus.Active)
        {
            throw new FulfillmentRuleException($"Only an active stock reservation can end (it is {Status}).");
        }

        Status = status;
        EndReason = Trim(reason);
        UpdatedAt = now;
    }

    private static string Trim(string reason)
    {
        var value = string.IsNullOrWhiteSpace(reason) ? "released" : reason.Trim();
        return value.Length <= 200 ? value : value[..200];
    }
}
