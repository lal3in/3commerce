using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using MassTransit;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.Ordering.Domain;
using ThreeCommerce.Ordering.Infrastructure;
using ThreeCommerce.Payments.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// A checkout retry never charges twice (ADR-0074, audit money F23 / messaging F14). Checkout records the attempt, starts
/// its saga and clears the cart in one transaction BEFORE Payments authorizes, under a per-cart lock, and a request with
/// an Idempotency-Key the cart already used re-attaches to that checkout: the same order, ONE Payment, ONE sale.
/// Real Ordering + Payments hosts over a real broker (fake PSP); the timeout and refusal cases run on a second Ordering
/// replica whose AuthorizePayment client is wrapped to lose one answer or report one fault.
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase3Collection.Name)]
public class CheckoutIdempotencyTests(Phase3Fixture fixture)
{
    private sealed record CheckoutResponseDto(Guid OrderId, string? ClientSecret, long NetMinor, long GrossMinor, string Currency);

    private sealed record StatusDto(Guid Id, string Status);

    private sealed record CartDto(List<CartLineDto> Items);

    private sealed record CartLineDto(Guid ProductId, int Quantity);

    private static object CheckoutBody() => new
    {
        email = "idem@example.com",
        shippingAddress = new { name = "I", line1 = "1 St", city = "Berlin", postcode = "10115", country = "DE" },
    };

    private static Task<HttpResponseMessage> CheckoutAsync(HttpClient shopper, string? key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/checkout") { Content = JsonContent.Create(CheckoutBody()) };
        if (key is not null)
        {
            request.Headers.Add("Idempotency-Key", key);
        }

        return shopper.SendAsync(request);
    }

    private static async Task<CheckoutResponseDto> CreatedAsync(HttpResponseMessage response)
    {
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Created, $"expected 201, got {(int)response.StatusCode}: {raw}");
        return System.Text.Json.JsonSerializer.Deserialize<CheckoutResponseDto>(raw, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web))!;
    }

    private static async Task<HttpClient> ShopperWithCartAsync(WebApplicationFactory<ThreeCommerce.Ordering.Api.IApiMarker> host, Guid productId)
    {
        var shopper = host.CreateClient();
        (await shopper.PostAsJsonAsync("/cart/items", new { productId, quantity = 1 })).EnsureSuccessStatusCode();
        return shopper;
    }

    [Fact]
    public async Task A_retry_with_the_same_key_re_attaches_to_one_order_one_payment_and_one_sale()
    {
        var productId = await fixture.SeedProductAsync(3_000);
        using var shopper = await ShopperWithCartAsync(fixture.Ordering, productId);
        var key = Guid.NewGuid().ToString();

        var first = await CreatedAsync(await CheckoutAsync(shopper, key));
        var retry = await CheckoutAsync(shopper, key);
        var again = await CreatedAsync(retry);

        Assert.Equal(first.OrderId, again.OrderId);
        Assert.Equal(first.GrossMinor, again.GrossMinor);
        Assert.Equal(first.ClientSecret, again.ClientSecret); // the SAME intent
        Assert.True(retry.Headers.Contains("Idempotent-Replayed"));
        Assert.Equal(1, await PaymentCountAsync(first.OrderId));

        await PayAsync(first.OrderId, first.GrossMinor);
        await WaitForStatusAsync(shopper, first.OrderId, "Confirmed");

        // After the order is placed the key still answers with it — never a second checkout, never a second charge.
        var placed = await CreatedAsync(await CheckoutAsync(shopper, key));
        Assert.Equal(first.OrderId, placed.OrderId);
        Assert.Null(placed.ClientSecret);
        Assert.Equal(1, await PaymentCountAsync(first.OrderId));
        Assert.Equal(1, await SaleCountAsync(first.OrderId));
        Assert.Equal(1, await AttemptCountForKeyAsync(key));
    }

    [Fact]
    public async Task A_concurrent_double_submit_with_one_key_charges_once()
    {
        var productId = await fixture.SeedProductAsync(3_100);
        using var shopper = await ShopperWithCartAsync(fixture.Ordering, productId);
        var key = Guid.NewGuid().ToString();

        var responses = await Task.WhenAll(CheckoutAsync(shopper, key), CheckoutAsync(shopper, key));

        var orders = new List<CheckoutResponseDto>();
        foreach (var response in responses)
        {
            orders.Add(await CreatedAsync(response)); // both answer with the one checkout
        }

        Assert.Single(orders.Select(o => o.OrderId).Distinct());
        Assert.Equal(1, await PaymentCountAsync(orders[0].OrderId));
        Assert.Equal(1, await AttemptCountForKeyAsync(key));
    }

    [Fact]
    public async Task A_concurrent_double_submit_with_different_keys_checks_the_cart_out_once()
    {
        var productId = await fixture.SeedProductAsync(3_200);
        using var shopper = await ShopperWithCartAsync(fixture.Ordering, productId);
        var keys = new[] { Guid.NewGuid().ToString(), Guid.NewGuid().ToString() };

        var responses = await Task.WhenAll(CheckoutAsync(shopper, keys[0]), CheckoutAsync(shopper, keys[1]));

        var won = Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        var lost = Assert.Single(responses, r => r.StatusCode != HttpStatusCode.Created);
        var order = await CreatedAsync(won);
        // The loser read the cart only after the winner had cleared it (the per-cart lock): an empty cart — or, should the
        // lock ever be bypassed, the 409 backstop. Either way nothing of it reached Payments.
        var block = (await lost.Content.ReadFromJsonAsync<System.Text.Json.JsonElement>()).GetProperty("checkoutBlock").GetInt32();
        Assert.Contains(block, new[] { (int)CheckoutBlock.CartEmpty, (int)CheckoutBlock.CheckoutInProgress });
        Assert.Equal(1, await PaymentCountAsync(order.OrderId));
        Assert.Equal(1, await AttemptCountForKeyAsync(keys[0]) + await AttemptCountForKeyAsync(keys[1]));
    }

    [Fact]
    public async Task A_double_submit_without_a_key_never_reaches_payments_twice()
    {
        var productId = await fixture.SeedProductAsync(3_300);
        using var shopper = await ShopperWithCartAsync(fixture.Ordering, productId);

        var responses = await Task.WhenAll(CheckoutAsync(shopper, null), CheckoutAsync(shopper, null));

        var won = Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        var order = await CreatedAsync(won);
        Assert.Equal(1, await PaymentCountAsync(order.OrderId));
    }

    [Fact]
    public async Task A_timeout_after_payments_answered_is_retryable_and_the_retry_re_attaches_without_a_second_charge()
    {
        var authorizeSwitch = new AuthorizeSwitch();
        await using var replica = fixture.CreateOrderingReplica(services => authorizeSwitch.Install(services));
        var productId = await fixture.SeedProductAsync(3_400);
        using var shopper = await ShopperWithCartAsync(replica, productId);
        var key = Guid.NewGuid().ToString();

        // Payments authorizes (a saved card would be charged right here), but its answer arrives after the deadline.
        authorizeSwitch.Arm(AuthorizeSwitch.Mode.LoseTheAnswer);
        var timedOut = await CheckoutAsync(shopper, key);
        var problem = await ProblemAssert.CheckoutRefusedAsync(timedOut, HttpStatusCode.ServiceUnavailable, (int)CheckoutBlock.PaymentUnavailable);
        Assert.DoesNotContain("nothing was booked", problem.GetProperty("detail").GetString(), StringComparison.OrdinalIgnoreCase);
        Assert.True(problem.GetProperty("retryable").GetBoolean());
        Assert.NotNull(timedOut.Headers.RetryAfter);
        var orderId = problem.GetProperty("orderId").GetGuid();
        Assert.Equal(1, await PaymentCountAsync(orderId)); // it WAS authorized

        // The shopper submits again with the same key: the same order, the same Payment.
        var retry = await CreatedAsync(await CheckoutAsync(shopper, key));
        Assert.Equal(orderId, retry.OrderId);
        Assert.Equal(1, await PaymentCountAsync(orderId));

        await PayAsync(orderId, retry.GrossMinor);
        await WaitForStatusAsync(shopper, orderId, "Confirmed");
        Assert.Equal(1, await SaleCountAsync(orderId));
        Assert.Equal($"pi_fake_{orderId:N}", await AttemptIntentAsync(orderId)); // filled in by the re-attached answer
    }

    [Fact]
    public async Task A_refused_authorization_cancels_the_checkout_and_gives_the_cart_back()
    {
        var authorizeSwitch = new AuthorizeSwitch();
        await using var replica = fixture.CreateOrderingReplica(services => authorizeSwitch.Install(services));
        var productId = await fixture.SeedProductAsync(3_500);
        using var shopper = await ShopperWithCartAsync(replica, productId);
        var key = Guid.NewGuid().ToString();

        authorizeSwitch.Arm(AuthorizeSwitch.Mode.Refuse);
        var refused = await CheckoutAsync(shopper, key);
        var problem = await ProblemAssert.CheckoutRefusedAsync(refused, HttpStatusCode.PaymentRequired, (int)CheckoutBlock.PaymentNotAuthorized);
        var orderId = problem.GetProperty("orderId").GetGuid();

        Assert.Equal("Cancelled", (await shopper.GetFromJsonAsync<StatusDto>($"/orders/{orderId}/status"))!.Status);
        var cart = await shopper.GetFromJsonAsync<CartDto>("/cart");
        Assert.Contains(cart!.Items, i => i.ProductId == productId && i.Quantity == 1);
        Assert.Equal(0, await PaymentCountAsync(orderId));

        // The key is spent; a new submission (new key) checks the restored cart out.
        var closed = await CheckoutAsync(shopper, key);
        var closedProblem = await ProblemAssert.CheckoutRefusedAsync(closed, HttpStatusCode.Conflict, (int)CheckoutBlock.CheckoutClosed);
        Assert.Equal(orderId, closedProblem.GetProperty("orderId").GetGuid());
        Assert.Equal((int)CheckoutAttemptStatus.Cancelled, closedProblem.GetProperty("attemptStatus").GetInt32()); // a number
        var next = await CreatedAsync(await CheckoutAsync(shopper, Guid.NewGuid().ToString()));
        Assert.NotEqual(orderId, next.OrderId);
        Assert.Equal(1, await PaymentCountAsync(next.OrderId));
    }

    [Fact]
    public async Task A_new_key_on_a_new_cart_is_a_new_order()
    {
        var productId = await fixture.SeedProductAsync(3_600);
        using var shopper = await ShopperWithCartAsync(fixture.Ordering, productId);
        var first = await CreatedAsync(await CheckoutAsync(shopper, Guid.NewGuid().ToString()));

        (await shopper.PostAsJsonAsync("/cart/items", new { productId, quantity = 2 })).EnsureSuccessStatusCode();
        var second = await CreatedAsync(await CheckoutAsync(shopper, Guid.NewGuid().ToString()));

        Assert.NotEqual(first.OrderId, second.OrderId);
        Assert.Equal(2 * first.NetMinor, second.NetMinor);
        Assert.Equal(1, await PaymentCountAsync(first.OrderId));
        Assert.Equal(1, await PaymentCountAsync(second.OrderId));
    }

    [Fact]
    public async Task A_malformed_key_is_a_400_problem()
    {
        var productId = await fixture.SeedProductAsync(3_700);
        using var shopper = await ShopperWithCartAsync(fixture.Ordering, productId);

        var response = await CheckoutAsync(shopper, new string('k', CheckoutIdempotency.MaxKeyLength + 1));

        await ProblemAssert.CheckoutRefusedAsync(response, HttpStatusCode.BadRequest, (int)CheckoutBlock.InvalidIdempotencyKey);
        Assert.Contains((await shopper.GetFromJsonAsync<CartDto>("/cart"))!.Items, i => i.ProductId == productId); // untouched
    }

    private async Task<int> PaymentCountAsync(Guid orderId)
    {
        using var scope = fixture.Payments.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.Payments.CountAsync(p => p.OrderId == orderId);
    }

    private async Task<int> SaleCountAsync(Guid orderId)
    {
        using var scope = fixture.Payments.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.JournalEntries.CountAsync(e => e.Reference == orderId.ToString());
    }

    private async Task<int> AttemptCountForKeyAsync(string key)
    {
        using var scope = fixture.Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        return await db.CheckoutAttempts.CountAsync(a => a.IdempotencyKey == key);
    }

    private async Task<string> AttemptIntentAsync(Guid orderId)
    {
        using var scope = fixture.Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        return await db.CheckoutAttempts.Where(a => a.Id == orderId).Select(a => a.PaymentIntentId).SingleAsync();
    }

    /// <summary>The PSP's success for this order (the fake provider's intent id), once the saga has started.</summary>
    private async Task PayAsync(Guid orderId, long grossMinor)
    {
        await Eventually.UntilAsync(
            async () =>
            {
                using var scope = fixture.Ordering.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
                return await db.CheckoutStates.AnyAsync(s => s.CorrelationId == orderId);
            },
            () => new TimeoutException($"Checkout saga for {orderId} did not start."),
            TimeSpan.FromSeconds(20), interval: TimeSpan.FromMilliseconds(250));

        using var payments = fixture.Payments.CreateClient();
        (await payments.PostAsync($"/dev/simulate-payment/pi_fake_{orderId:N}?amountMinor={grossMinor}", null)).EnsureSuccessStatusCode();
    }

    private static async Task WaitForStatusAsync(HttpClient client, Guid orderId, string expected) =>
        await Eventually.UntilAsync(
            async () => (await client.GetFromJsonAsync<StatusDto>($"/orders/{orderId}/status"))?.Status == expected,
            () => new TimeoutException($"Order {orderId} did not reach {expected}."),
            interval: TimeSpan.FromMilliseconds(300));

    /// <summary>
    /// Wraps a replica's <see cref="IRequestClient{AuthorizePayment}"/>: once armed, the next authorization either loses
    /// Payments' answer (Payments DID authorize; the caller sees <see cref="RequestTimeoutException"/>) or is refused
    /// without reaching Payments (<see cref="RequestFaultException"/>). Everything else passes straight through.
    /// </summary>
    private sealed class AuthorizeSwitch
    {
        public enum Mode
        {
            None = 0,
            LoseTheAnswer = 1,
            Refuse = 2,
        }

        private int _armed;

        public void Arm(Mode mode) => Interlocked.Exchange(ref _armed, (int)mode);

        public Mode Take() => (Mode)Interlocked.Exchange(ref _armed, (int)Mode.None);

        public void Install(IServiceCollection services) =>
            services.AddScoped(sp => AuthorizeClientProxy.Wrap(
                sp.GetRequiredService<IScopedClientFactory>().CreateRequestClient<AuthorizePayment>(), this));
    }

    /// <summary>The <see cref="DispatchProxy"/> behind <see cref="AuthorizeSwitch"/> (IRequestClient has many overloads).</summary>
    public class AuthorizeClientProxy : DispatchProxy
    {
        private IRequestClient<AuthorizePayment> _inner = null!;
        private object _switch = null!;

        internal static IRequestClient<AuthorizePayment> Wrap(IRequestClient<AuthorizePayment> inner, object authorizeSwitch)
        {
            var proxy = Create<IRequestClient<AuthorizePayment>, AuthorizeClientProxy>();
            var self = (AuthorizeClientProxy)(object)proxy;
            self._inner = inner;
            self._switch = authorizeSwitch;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            if (targetMethod.Name == nameof(IRequestClient<AuthorizePayment>.GetResponse)
                && targetMethod.ReturnType == typeof(Task<Response<AuthorizePaymentResult>>))
            {
                switch (((AuthorizeSwitch)_switch).Take())
                {
                    case AuthorizeSwitch.Mode.LoseTheAnswer:
                        return LoseTheAnswerAsync((Task<Response<AuthorizePaymentResult>>)targetMethod.Invoke(_inner, args)!);
                    case AuthorizeSwitch.Mode.Refuse:
                        return Task.FromException<Response<AuthorizePaymentResult>>(new RequestFaultException());
                }
            }

            return targetMethod.Invoke(_inner, args);
        }

        private static async Task<Response<AuthorizePaymentResult>> LoseTheAnswerAsync(Task<Response<AuthorizePaymentResult>> answered)
        {
            await answered; // Payments authorized and persisted its Payment…
            throw new RequestTimeoutException("authorize-answer-lost"); // …but the caller never hears of it.
        }
    }
}
