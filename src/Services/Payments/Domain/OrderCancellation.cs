namespace ThreeCommerce.Payments.Domain;

/// <summary>
/// Payments' own record that an order was cancelled (ADR-0076), projected from <c>OrderCancelled</c> — the checkout timed
/// out, its payment failed or was not authorized, or an operator cancelled an unpaid order. From then on the order must
/// not be charged: a new authorization for it is refused, its open intent is cancelled at the provider, and a payment that
/// succeeds anyway (a late webhook, a provider that charged while we cancelled) is booked and then refunded automatically
/// instead of confirming the order. One row per order; platform-scoped like the payments it guards (keyed by order id).
/// </summary>
public sealed class OrderCancellation
{
    public Guid OrderId { get; init; }

    /// <summary>The reason the order was cancelled, as <c>OrderCancelled</c> carried it (e.g. <c>checkout timed out</c>).</summary>
    public required string Reason { get; init; }

    public DateTimeOffset CancelledAt { get; init; }
}
