using MassTransit;

namespace ThreeCommerce.Ordering.Infrastructure.Sagas;

/// <summary>Persisted checkout saga instance (correlated by OrderId).</summary>
public class CheckoutState : SagaStateMachineInstance
{
    public Guid CorrelationId { get; set; }
    public required string CurrentState { get; set; }
    public string? PaymentIntentId { get; set; }
    public long AmountMinor { get; set; }
    public string? Email { get; set; }
    public string? Currency { get; set; }

    /// <summary>
    /// Legacy: the token of the in-memory scheduled timeout (before ADR-0073). Nothing writes it any more; the
    /// column stays so a replica still running the previous build can load and save saga rows during a rollout.
    /// </summary>
    public Guid? TimeoutTokenId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// The payment window's deadline (ADR-0073) — the durable timer. Persisted with the saga in the same
    /// transaction that starts it, so a restart, crash or redeploy can't lose it; the <c>checkout-expiry</c>
    /// sweep times out every AwaitingPayment saga past it.
    /// </summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>When the expiry sweep last sent this saga its <see cref="CheckoutExpired"/> (null = never).</summary>
    public DateTimeOffset? ExpirySweptAt { get; set; }
}
