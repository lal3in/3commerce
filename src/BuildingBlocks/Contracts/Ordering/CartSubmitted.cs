namespace ThreeCommerce.BuildingBlocks.Contracts.Ordering;

/// <summary>
/// Starts the checkout saga — the async remainder of a checkout: waiting for payment success/failure/timeout.
/// <para>
/// Since ADR-0074 it is published in the same transaction that records the checkout attempt and clears the cart, BEFORE
/// Payments is asked to authorize, so the saga exists before any money can move. <see cref="PaymentIntentId"/> is
/// therefore EMPTY on every message published since then (the intent is recorded on the attempt once Payments answers);
/// it is kept for back-compatibility, and consumers must not rely on it. The saga correlates by <see cref="OrderId"/>.
/// </para>
/// </summary>
public record CartSubmitted(
    Guid OrderId,
    string PaymentIntentId,
    long AmountMinor,
    string Currency,
    string Email);
