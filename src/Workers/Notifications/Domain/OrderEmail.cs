namespace ThreeCommerce.Workers.Notifications.Domain;

/// <summary>
/// Projection of <c>OrderConfirmed</c>: which address an order's later emails (tracking) go to. Persisted so a worker
/// restart or a second replica still reaches the shopper (audit E9/F9, ADR-0102). Personal data, so rows are purged
/// after <c>Notifications:OrderEmailRetentionDays</c> (default 180).
/// </summary>
public sealed class OrderEmail
{
    public Guid OrderId { get; init; }
    public required string Email { get; set; }
    public DateTimeOffset RecordedAt { get; set; }
}
