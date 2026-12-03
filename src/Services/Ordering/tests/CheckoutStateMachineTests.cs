using MassTransit;
using MassTransit.Testing;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Contracts.Ordering;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.Ordering.Infrastructure.Sagas;

namespace ThreeCommerce.Ordering.Tests;

/// <summary>
/// The checkout saga's durable timeout (ADR-0073, audit A3): the deadline is stamped on the saga row when it
/// starts, and an expiry (sent by the checkout-expiry sweep) takes the one timeout path — OrderCancelled with
/// the timeout reason. A late or repeated expiry for a finished checkout is discarded, never faulted.
/// </summary>
public sealed class CheckoutStateMachineTests
{
    [Fact]
    public async Task Cart_submitted_awaits_payment_with_its_deadline_on_the_saga_row()
    {
        await using var provider = Build();
        var harness = await StartAsync(provider);
        var saga = harness.GetSagaStateMachineHarness<CheckoutStateMachine, CheckoutState>();
        var orderId = Guid.CreateVersion7();

        await harness.Bus.Publish(Submitted(orderId));

        Assert.True((await saga.Exists(orderId, m => m.AwaitingPayment)).HasValue);
        var instance = saga.Sagas.Contains(orderId);
        Assert.Equal(instance.CreatedAt + CheckoutStateMachine.PaymentWindow, instance.ExpiresAt);
        Assert.Equal(TimeSpan.FromMinutes(30), CheckoutStateMachine.PaymentWindow);
        Assert.Null(instance.TimeoutTokenId); // no in-process scheduled message any more
    }

    [Fact]
    public async Task Expiry_cancels_the_checkout_with_the_timeout_reason()
    {
        await using var provider = Build();
        var harness = await StartAsync(provider);
        var saga = harness.GetSagaStateMachineHarness<CheckoutStateMachine, CheckoutState>();
        var orderId = Guid.CreateVersion7();
        await harness.Bus.Publish(Submitted(orderId));
        Assert.True((await saga.Exists(orderId, m => m.AwaitingPayment)).HasValue);

        await harness.Bus.Publish(new CheckoutExpired(orderId));

        Assert.True(await harness.Published.Any<OrderCancelled>(m =>
            m.Context.Message.OrderId == orderId && m.Context.Message.Reason == CheckoutStateMachine.TimedOutReason));
        Assert.False((await saga.NotExists(orderId)).HasValue); // finalized and removed
        Assert.False(await harness.Published.Any<CheckoutCompleted>(m => m.Context.Message.OrderId == orderId));
    }

    [Fact]
    public async Task Expiry_after_payment_is_discarded_and_never_cancels_a_paid_checkout()
    {
        await using var provider = Build();
        var harness = await StartAsync(provider);
        var saga = harness.GetSagaStateMachineHarness<CheckoutStateMachine, CheckoutState>();
        var orderId = Guid.CreateVersion7();
        await harness.Bus.Publish(Submitted(orderId));
        Assert.True((await saga.Exists(orderId, m => m.AwaitingPayment)).HasValue);
        await harness.Bus.Publish(new PaymentSucceeded(orderId, "pi_test", 1_000));
        Assert.True(await harness.Published.Any<CheckoutCompleted>(m => m.Context.Message.OrderId == orderId));

        // A late (or repeated) expiry: the saga is gone, so it must be dropped quietly.
        await harness.Bus.Publish(new CheckoutExpired(orderId));
        Assert.True(await harness.Consumed.Any<CheckoutExpired>(m => m.Context.Message.OrderId == orderId));

        Assert.False(await harness.Published.Any<OrderCancelled>(m => m.Context.Message.OrderId == orderId));
        Assert.False(await harness.Published.Any<Fault<CheckoutExpired>>());
    }

    [Fact]
    public async Task Expiry_for_an_unknown_checkout_is_discarded()
    {
        await using var provider = Build();
        var harness = await StartAsync(provider);
        var orderId = Guid.CreateVersion7();

        await harness.Bus.Publish(new CheckoutExpired(orderId));

        Assert.True(await harness.Consumed.Any<CheckoutExpired>(m => m.Context.Message.OrderId == orderId));
        Assert.False(await harness.Published.Any<Fault<CheckoutExpired>>());
        Assert.False(await harness.Published.Any<OrderCancelled>(m => m.Context.Message.OrderId == orderId));
    }

    [Fact]
    public async Task A_saga_started_before_authorization_has_no_intent_yet_and_still_confirms_on_payment()
    {
        // ADR-0074: checkout starts the saga BEFORE Payments authorizes, so CartSubmitted carries no intent id.
        await using var provider = Build();
        var harness = await StartAsync(provider);
        var saga = harness.GetSagaStateMachineHarness<CheckoutStateMachine, CheckoutState>();
        var orderId = Guid.CreateVersion7();

        await harness.Bus.Publish(new CartSubmitted(orderId, string.Empty, 1_000, "EUR", "shopper@example.test"));
        Assert.True((await saga.Exists(orderId, m => m.AwaitingPayment)).HasValue);

        await harness.Bus.Publish(new PaymentSucceeded(orderId, "pi_test", 1_000));
        Assert.True(await harness.Published.Any<CheckoutCompleted>(m => m.Context.Message.OrderId == orderId));
    }

    [Fact]
    public async Task A_refused_authorization_cancels_the_checkout_with_its_reason()
    {
        await using var provider = Build();
        var harness = await StartAsync(provider);
        var saga = harness.GetSagaStateMachineHarness<CheckoutStateMachine, CheckoutState>();
        var orderId = Guid.CreateVersion7();
        await harness.Bus.Publish(Submitted(orderId));
        Assert.True((await saga.Exists(orderId, m => m.AwaitingPayment)).HasValue);

        await harness.Bus.Publish(new CheckoutAuthorizationFailed(orderId));

        Assert.True(await harness.Published.Any<OrderCancelled>(m =>
            m.Context.Message.OrderId == orderId && m.Context.Message.Reason == CheckoutStateMachine.AuthorizationFailedReason));
        Assert.False((await saga.NotExists(orderId)).HasValue);
        Assert.False(await harness.Published.Any<CheckoutCompleted>(m => m.Context.Message.OrderId == orderId));
    }

    [Fact]
    public async Task A_refused_authorization_for_a_finished_checkout_is_discarded()
    {
        await using var provider = Build();
        var harness = await StartAsync(provider);
        var orderId = Guid.CreateVersion7();

        await harness.Bus.Publish(new CheckoutAuthorizationFailed(orderId));

        Assert.True(await harness.Consumed.Any<CheckoutAuthorizationFailed>(m => m.Context.Message.OrderId == orderId));
        Assert.False(await harness.Published.Any<Fault<CheckoutAuthorizationFailed>>());
        Assert.False(await harness.Published.Any<OrderCancelled>(m => m.Context.Message.OrderId == orderId));
    }

    private static CartSubmitted Submitted(Guid orderId) => new(orderId, "pi_test", 1_000, "EUR", "shopper@example.test");

    private static ServiceProvider Build() => new ServiceCollection()
        .AddMassTransitTestHarness(x => x.AddSagaStateMachine<CheckoutStateMachine, CheckoutState>().InMemoryRepository())
        .BuildServiceProvider(true);

    private static async Task<ITestHarness> StartAsync(ServiceProvider provider)
    {
        var harness = provider.GetRequiredService<ITestHarness>();
        await harness.Start();
        return harness;
    }
}
