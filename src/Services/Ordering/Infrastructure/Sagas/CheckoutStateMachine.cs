using MassTransit;
using ThreeCommerce.BuildingBlocks.Contracts.Ordering;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;

namespace ThreeCommerce.Ordering.Infrastructure.Sagas;

/// <summary>
/// Orchestrates checkout after the intent exists (ADR-0007). CartSubmitted starts it in
/// AwaitingPayment and stamps the payment window's deadline (<see cref="CheckoutState.ExpiresAt"/>) on
/// the saga row; the terminal transitions publish OrderConfirmed / OrderCancelled (consumed by the
/// order-status updater, Notifications, and Fulfillment). Out-of-order webhooks are tolerated by the
/// state guards.
/// <para>
/// The timeout is DURABLE (ADR-0073): the deadline lives in Postgres with the saga, and the
/// <c>checkout-expiry</c> sweep sends <see cref="CheckoutExpired"/> to every saga past it — after a
/// restart, a crash or a redeploy, and on whichever replica runs the sweep. There is no in-process
/// scheduled message to lose.
/// </para>
/// </summary>
public sealed class CheckoutStateMachine : MassTransitStateMachine<CheckoutState>
{
    /// <summary>How long a shopper has to pay before the checkout is cancelled.</summary>
    public static readonly TimeSpan PaymentWindow = TimeSpan.FromMinutes(30);

    /// <summary>The reason every timed-out checkout is cancelled with (the timeout path's compensation).</summary>
    public const string TimedOutReason = "checkout timed out";

    public State AwaitingPayment { get; private set; } = null!;
    public State Confirmed { get; private set; } = null!;
    public State Cancelled { get; private set; } = null!;

    public Event<CartSubmitted> CartSubmitted { get; private set; } = null!;
    public Event<PaymentSucceeded> PaymentSucceeded { get; private set; } = null!;
    public Event<PaymentFailed> PaymentFailed { get; private set; } = null!;

    /// <summary>
    /// The payment window ran out. Sent by the expiry sweep (and, during the ADR-0073 rollout, by an old
    /// replica's in-memory scheduler). A late or repeated expiry for a saga that has already finished
    /// finds no instance and is discarded — never faulted into the error queue.
    /// </summary>
    public Event<CheckoutExpired> Expired { get; private set; } = null!;

    public CheckoutStateMachine()
    {
        InstanceState(x => x.CurrentState);

        Event(() => CartSubmitted, e => e.CorrelateById(c => c.Message.OrderId));
        Event(() => PaymentSucceeded, e => e.CorrelateById(c => c.Message.OrderId));
        Event(() => PaymentFailed, e => e.CorrelateById(c => c.Message.OrderId));
        Event(() => Expired, e =>
        {
            e.CorrelateById(c => c.Message.OrderId);
            e.OnMissingInstance(m => m.Discard());
        });

        Initially(
            When(CartSubmitted)
                .Then(c =>
                {
                    c.Saga.PaymentIntentId = c.Message.PaymentIntentId;
                    c.Saga.AmountMinor = c.Message.AmountMinor;
                    c.Saga.Email = c.Message.Email;
                    c.Saga.Currency = c.Message.Currency;
                    c.Saga.CreatedAt = DateTimeOffset.UtcNow;
                    c.Saga.ExpiresAt = c.Saga.CreatedAt + PaymentWindow;
                })
                .TransitionTo(AwaitingPayment));

        During(AwaitingPayment,
            When(PaymentSucceeded)
                // Signal payment settled; the Order aggregate owner publishes the rich
                // OrderConfirmed (with lines). Records have no default ctor → publish the
                // constructed instance directly, never Init<T>.
                .Publish(c => new CheckoutCompleted(c.Saga.CorrelationId))
                .TransitionTo(Confirmed)
                .Finalize(),
            When(PaymentFailed)
                .Publish(c => new OrderCancelled(c.Saga.CorrelationId, c.Message.Reason))
                .TransitionTo(Cancelled)
                .Finalize(),
            When(Expired)
                .Publish(c => new OrderCancelled(c.Saga.CorrelationId, TimedOutReason))
                .TransitionTo(Cancelled)
                .Finalize());

        SetCompletedWhenFinalized();
    }
}

/// <summary>The payment window of a checkout ran out (internal to Ordering; sent by the expiry sweep).</summary>
public record CheckoutExpired(Guid OrderId);
