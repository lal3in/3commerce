using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.Fulfillment.Domain;
using ThreeCommerce.Fulfillment.Infrastructure;
using ThreeCommerce.Fulfillment.Infrastructure.Scheduling;
using ThreeCommerce.Ordering.Api.Endpoints;
using ThreeCommerce.Ordering.Infrastructure;
using ThreeCommerce.Ordering.Infrastructure.Scheduling;
using ThreeCommerce.Payments.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Warehouse stock is held at checkout (ADR-0078, audit A8 / money F15 + messaging F15), across real Ordering,
/// Fulfillment and Payments hosts on Postgres + RabbitMQ. Two shoppers can no longer both pay for the last unit: the
/// second is refused 409 OutOfStock before anything is recorded or charged. A hold is given back when its checkout is
/// cancelled (here: timed out), swept once it outlives its window, consumed when the order is confirmed — and a paid
/// order that stock can no longer cover is put on an Inventory hold and announced, never shipped short. Dropship and
/// digital lines hold no stock.
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase3Collection.Name)]
public class StockReservationTests(Phase3Fixture fixture)
{
    private static readonly Guid TenantId = Phase3Fixture.DefaultTenantId;

    private sealed record CheckoutResponseDto(Guid OrderId, long NetMinor, long GrossMinor);

    private sealed record StatusDto(Guid Id, string Status);

    private sealed record CartDto(Guid CartId, List<CartLineDto> Items);

    private sealed record CartLineDto(Guid ProductId, int Quantity);

    private static object Checkout() => new
    {
        email = "stock@example.com",
        shippingAddress = new { name = "B", line1 = "1 St", city = "Berlin", postcode = "10115", country = "DE" },
    };

    [Fact]
    public async Task Two_checkouts_for_the_last_unit_one_is_held_the_other_refused_409_before_any_charge()
    {
        var (productId, _) = await fixture.SeedSuppliedProductAsync(
            priceMinor: 2_500, supplierCostMinor: 0, fulfilmentType: FulfilmentType.Warehouse);
        await fixture.SeedWarehouseStockAsync(productId, 1);

        using var first = fixture.Ordering.CreateClient();
        using var second = fixture.Ordering.CreateClient();
        (await first.PostAsJsonAsync("/cart/items", new { productId, quantity = 1 })).EnsureSuccessStatusCode();
        (await second.PostAsJsonAsync("/cart/items", new { productId, quantity = 1 })).EnsureSuccessStatusCode();

        var responses = await Task.WhenAll(first.PostAsJsonAsync("/checkout", Checkout()), second.PostAsJsonAsync("/checkout", Checkout()));

        var won = Assert.Single(responses, r => r.StatusCode == HttpStatusCode.Created);
        var lost = Assert.Single(responses, r => r.StatusCode != HttpStatusCode.Created);
        var problem = await ProblemAssert.CheckoutRefusedAsync(
            lost, HttpStatusCode.Conflict, (int)ThreeCommerce.Ordering.Domain.CheckoutBlock.OutOfStock);
        var shortage = Assert.Single(problem.GetProperty("shortages").EnumerateArray());
        Assert.Equal(productId, shortage.GetProperty("productId").GetGuid());
        Assert.Equal(1, shortage.GetProperty("requested").GetInt32());
        Assert.Equal(0, shortage.GetProperty("available").GetInt32());

        var order = (await won.Content.ReadFromJsonAsync<CheckoutResponseDto>())!;

        // The refused checkout recorded nothing and asked Payments for nothing: exactly one attempt sells this product,
        // exactly one Payment exists for it, and the loser's cart is unchanged.
        var attemptIds = await AttemptIdsForAsync(productId);
        Assert.Equal(new[] { order.OrderId }, attemptIds);
        await Eventually.UntilAsync(
            async () => await PaymentCountAsync(attemptIds) == 1,
            () => new TimeoutException($"Payments did not record the winning order {order.OrderId}."),
            TimeSpan.FromSeconds(20), interval: TimeSpan.FromMilliseconds(250));
        var loserClient = ReferenceEquals(lost, responses[0]) ? first : second;
        var loserCart = await loserClient.GetFromJsonAsync<CartDto>("/cart");
        Assert.Contains(loserCart!.Items, i => i.ProductId == productId && i.Quantity == 1);

        // The winner holds the unit until its payment window (+ grace) — nothing else can sell it.
        var (onHand, reserved) = await StockAsync(productId);
        Assert.Equal((1, 1), (onHand, reserved));
        var hold = await ReservationAsync(order.OrderId);
        Assert.Equal(StockReservationStatus.Active, hold!.Status);
        var window = ThreeCommerce.Ordering.Infrastructure.Sagas.CheckoutStateMachine.PaymentWindow + CheckoutEndpoints.StockHoldGrace;
        Assert.InRange(hold.ExpiresAt!.Value, DateTimeOffset.UtcNow + window - TimeSpan.FromMinutes(2), DateTimeOffset.UtcNow + window);

        // Paying confirms the order, and confirming CONSUMES the hold: on-hand and reserved both drop by the unit.
        await PayAsync(first, order);
        await Eventually.UntilAsync(
            async () => (await ReservationAsync(order.OrderId))?.Status == StockReservationStatus.Confirmed,
            () => new TimeoutException($"The stock hold of {order.OrderId} was not consumed."),
            TimeSpan.FromSeconds(30), interval: TimeSpan.FromMilliseconds(300));
        Assert.Equal((0, 0), await StockAsync(productId));
        Assert.True(await HasShipmentAsync(order.OrderId));
        Assert.Equal(1, await MovedAsync(order.OrderId, InventoryMovementType.OrderConfirmed));
        Assert.Equal(0, await fixture.TrialBalanceAsync());
    }

    [Fact]
    public async Task A_timed_out_checkout_gives_its_stock_back()
    {
        var (productId, _) = await fixture.SeedSuppliedProductAsync(
            priceMinor: 1_200, supplierCostMinor: 0, fulfilmentType: FulfilmentType.Warehouse);
        await fixture.SeedWarehouseStockAsync(productId, 2);

        using var shopper = fixture.Ordering.CreateClient();
        (await shopper.PostAsJsonAsync("/cart/items", new { productId, quantity = 2 })).EnsureSuccessStatusCode();
        var checkout = await shopper.PostAsJsonAsync("/checkout", Checkout());
        await EnsureCreatedAsync(checkout);
        var order = (await checkout.Content.ReadFromJsonAsync<CheckoutResponseDto>())!;
        Assert.Equal((2, 2), await StockAsync(productId));

        // The payment window runs out (the saga's deadline is moved into the past) → OrderCancelled("checkout timed out").
        await WaitForSagaAsync(order.OrderId);
        using (var scope = fixture.Ordering.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
            await db.CheckoutStates.Where(s => s.CorrelationId == order.OrderId)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)));
            await scope.ServiceProvider.GetRequiredService<CheckoutExpirySweeper>().SweepAsync(DateTimeOffset.UtcNow, default);
        }

        await Eventually.UntilAsync(
            async () => (await ReservationAsync(order.OrderId))?.Status == StockReservationStatus.Released,
            () => new TimeoutException($"The stock hold of the timed-out checkout {order.OrderId} was not released."),
            TimeSpan.FromSeconds(30), interval: TimeSpan.FromMilliseconds(300));
        Assert.Equal((2, 0), await StockAsync(productId)); // sellable again
        Assert.Equal("order cancelled: checkout timed out", (await ReservationAsync(order.OrderId))!.EndReason);
        Assert.Equal(2, await MovedAsync(order.OrderId, InventoryMovementType.OrderCancelled));
    }

    [Fact]
    public async Task A_lapsed_hold_is_swept_a_paid_orders_hold_never_is_and_a_late_reservation_after_a_release_is_refused()
    {
        var productId = Guid.CreateVersion7();
        await fixture.SeedWarehouseStockAsync(productId, 10);
        var now = DateTimeOffset.UtcNow;
        var lapsed = Guid.CreateVersion7();
        var live = Guid.CreateVersion7();
        var paid = Guid.CreateVersion7();
        var abandoned = Guid.CreateVersion7();

        using (var scope = fixture.Fulfillment.Services.CreateScope())
        {
            var reservations = scope.ServiceProvider.GetRequiredService<ReservationService>();
            Assert.True((await reservations.ReserveAsync(TenantId, lapsed, [new(productId, null, 2)], now.AddMinutes(-1), default)).Reserved);
            Assert.True((await reservations.ReserveAsync(TenantId, live, [new(productId, null, 3)], now.AddMinutes(30), default)).Reserved);
            Assert.True((await reservations.ReserveAsync(TenantId, paid, [new(productId, null, 1)], now.AddMinutes(-1), default)).Reserved);
            Assert.Empty(await reservations.AllocateAsync(TenantId, paid, [new(productId, null, 1)], default)); // paid → pinned

            // Checkout gave up on `abandoned` before its reservation landed: the release leaves a tombstone, and the
            // reservation that arrives afterwards holds nothing.
            Assert.False(await reservations.ReleaseAsync(abandoned, TenantId, "stock reservation timed out", default));
            var late = await reservations.ReserveAsync(TenantId, abandoned, [new(productId, null, 1)], now.AddMinutes(30), default);
            Assert.False(late.Reserved);
            Assert.Empty(late.Shortages);
        }

        Assert.Equal((10, 6), await StockAsync(productId));

        StockReservationSweepResult swept;
        using (var scope = fixture.Fulfillment.Services.CreateScope())
        {
            swept = await scope.ServiceProvider.GetRequiredService<StockReservationExpirySweeper>().SweepAsync(now, default);
        }

        Assert.True(swept.LockAcquired);
        Assert.Contains(lapsed, swept.ExpiredOrderIds);
        Assert.DoesNotContain(live, swept.ExpiredOrderIds);
        Assert.DoesNotContain(paid, swept.ExpiredOrderIds);
        Assert.Equal(StockReservationStatus.Expired, (await ReservationAsync(lapsed))!.Status);
        Assert.Equal(2, await MovedAsync(lapsed, InventoryMovementType.ReservationExpired));
        Assert.Equal(StockReservationStatus.Active, (await ReservationAsync(live))!.Status);
        Assert.Null((await ReservationAsync(paid))!.ExpiresAt);
        Assert.Equal(StockReservationStatus.Released, (await ReservationAsync(abandoned))!.Status);
        Assert.Equal((10, 4), await StockAsync(productId)); // 3 (live) + 1 (paid) still held

        // Only one replica sweeps at a time: another holding the lock makes this run skip.
        using (var scope = fixture.Fulfillment.Services.CreateScope())
        {
            var other = scope.ServiceProvider.GetRequiredService<FulfillmentDbContext>();
            await using var tx = await other.Database.BeginTransactionAsync();
            Assert.True(await other.Database
                .SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock(hashtext('fulfillment.stock-reservation-expiry')) AS \"Value\"")
                .SingleAsync());
            using var sweeperScope = fixture.Fulfillment.Services.CreateScope();
            var skipped = await sweeperScope.ServiceProvider.GetRequiredService<StockReservationExpirySweeper>()
                .SweepAsync(now.AddHours(1), default);
            Assert.False(skipped.LockAcquired);
            await tx.RollbackAsync();
        }

        Assert.Equal(StockReservationStatus.Active, (await ReservationAsync(live))!.Status);
    }

    [Fact]
    public async Task A_paid_order_stock_no_longer_covers_is_held_and_announced_never_shipped_short()
    {
        var (productId, _) = await fixture.SeedSuppliedProductAsync(
            priceMinor: 3_000, supplierCostMinor: 0, fulfilmentType: FulfilmentType.Warehouse);
        var locationId = await fixture.SeedWarehouseStockAsync(productId, 1);
        var (shortfalls, observer) = await fixture.ObserveAsync<OrderStockShortfall>();
        try
        {
            using var shopper = fixture.Ordering.CreateClient();
            (await shopper.PostAsJsonAsync("/cart/items", new { productId, quantity = 1 })).EnsureSuccessStatusCode();
            var checkout = await shopper.PostAsJsonAsync("/checkout", Checkout());
            await EnsureCreatedAsync(checkout);
            var order = (await checkout.Content.ReadFromJsonAsync<CheckoutResponseDto>())!;

            // A stock count finds the unit gone (damaged) while the shopper pays: on-hand is set below the hold.
            await SetStockAsync(locationId, productId, 0);
            await PayAsync(shopper, order);

            // The confirmed order is NOT shipped short: an Inventory hold, the shortfall announced, no shipment.
            var shortfall = await WaitForAsync(() => shortfalls.FirstOrDefault(s => s.OrderId == order.OrderId), "OrderStockShortfall");
            var line = Assert.Single(shortfall.Lines);
            Assert.Equal((productId, 1, 0), (line.ProductId, line.Requested, line.Available));
            Assert.Equal(TenantId, shortfall.TenantId);
            OrderHold hold;
            using (var scope = fixture.Fulfillment.Services.CreateScope())
            {
                var holds = await scope.ServiceProvider.GetRequiredService<OrderHoldService>().ListAsync(TenantId, order.OrderId, default);
                hold = Assert.Single(holds);
            }

            Assert.Equal((shortfall.HoldId, HoldReason.Inventory, HoldStatus.Active), (hold.Id, hold.Reason, hold.Status));
            Assert.False(await HasShipmentAsync(order.OrderId));
            Assert.Equal((0, 1), await StockAsync(productId)); // the paid order keeps its claim; nothing was consumed

            // Releasing the hold while stock is still short holds it again — still not shipped.
            await ReleaseHoldAsync(hold.Id);
            Assert.False(await HasShipmentAsync(order.OrderId));
            Guid secondHoldId;
            using (var scope = fixture.Fulfillment.Services.CreateScope())
            {
                var holds = await scope.ServiceProvider.GetRequiredService<OrderHoldService>().ListAsync(TenantId, order.OrderId, default);
                secondHoldId = Assert.Single(holds, h => h.IsActive).Id;
            }

            // Restocked: releasing the hold now fulfils the order and consumes exactly the ordered unit.
            await SetStockAsync(locationId, productId, 3);
            await ReleaseHoldAsync(secondHoldId);
            Assert.True(await HasShipmentAsync(order.OrderId));
            Assert.Equal((2, 0), await StockAsync(productId));
            Assert.Equal(StockReservationStatus.Confirmed, (await ReservationAsync(order.OrderId))!.Status);
        }
        finally
        {
            await observer.StopAsync();
        }
    }

    [Fact]
    public async Task Dropship_and_digital_lines_hold_no_stock()
    {
        var (warehouse, _) = await fixture.SeedSuppliedProductAsync(
            priceMinor: 1_000, supplierCostMinor: 0, fulfilmentType: FulfilmentType.Warehouse);
        var (dropship, _) = await fixture.SeedSuppliedProductAsync(
            priceMinor: 1_100, supplierCostMinor: 0, fulfilmentType: FulfilmentType.Dropship);
        var (digital, _) = await fixture.SeedSuppliedProductAsync(
            priceMinor: 1_300, supplierCostMinor: 0, fulfilmentType: FulfilmentType.DigitalDownload);
        await fixture.SeedWarehouseStockAsync(warehouse, 1); // ONLY the warehouse product has (or needs) stock

        using var shopper = fixture.Ordering.CreateClient();
        foreach (var productId in new[] { warehouse, dropship, digital })
        {
            (await shopper.PostAsJsonAsync("/cart/items", new { productId, quantity = 2 })).EnsureSuccessStatusCode();
        }

        // Two of the warehouse product is more than its 1 in stock → refused, naming only that line.
        var refused = await shopper.PostAsJsonAsync("/checkout", Checkout());
        var problem = await ProblemAssert.CheckoutRefusedAsync(
            refused, HttpStatusCode.Conflict, (int)ThreeCommerce.Ordering.Domain.CheckoutBlock.OutOfStock);
        Assert.Equal(warehouse, Assert.Single(problem.GetProperty("shortages").EnumerateArray()).GetProperty("productId").GetGuid());

        // One warehouse unit + two dropship + two digital: only the warehouse line is held.
        (await shopper.PutAsJsonAsync($"/cart/items/{warehouse}", new { quantity = 1 })).EnsureSuccessStatusCode();
        Assert.Equal(3, (await shopper.GetFromJsonAsync<CartDto>("/cart"))!.Items.Count);

        var checkout = await shopper.PostAsJsonAsync("/checkout", Checkout());
        await EnsureCreatedAsync(checkout);
        var order = (await checkout.Content.ReadFromJsonAsync<CheckoutResponseDto>())!;

        using var scope = fixture.Fulfillment.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FulfillmentDbContext>();
        var held = await db.InventoryMovements.AsNoTracking()
            .Where(m => m.ReferenceId == order.OrderId && m.Type == InventoryMovementType.OrderReserved)
            .ToListAsync();
        var reservedLine = Assert.Single(held);
        Assert.Equal((warehouse, 1), (reservedLine.ProductId, reservedLine.Quantity));
        Assert.False(await db.InventoryItems.AnyAsync(i => i.ProductId == dropship || i.ProductId == digital));
    }

    private static async Task EnsureCreatedAsync(HttpResponseMessage response) =>
        Assert.True(response.StatusCode == HttpStatusCode.Created,
            $"checkout answered {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");

    private async Task PayAsync(HttpClient shopper, CheckoutResponseDto order)
    {
        await WaitForSagaAsync(order.OrderId);
        using var payments = fixture.Payments.CreateClient();
        (await payments.PostAsync($"/dev/simulate-payment/pi_fake_{order.OrderId:N}?amountMinor={order.GrossMinor}", null)).EnsureSuccessStatusCode();
        await Eventually.UntilAsync(
            async () => (await shopper.GetFromJsonAsync<StatusDto>($"/orders/{order.OrderId}/status"))?.Status == "Confirmed",
            () => new TimeoutException($"Order {order.OrderId} did not confirm."),
            TimeSpan.FromSeconds(30), interval: TimeSpan.FromMilliseconds(300));
    }

    private async Task WaitForSagaAsync(Guid orderId) =>
        await Eventually.UntilAsync(
            async () =>
            {
                using var scope = fixture.Ordering.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
                return await db.CheckoutStates.AnyAsync(s => s.CorrelationId == orderId);
            },
            () => new TimeoutException($"Checkout saga for {orderId} did not start."),
            TimeSpan.FromSeconds(20), interval: TimeSpan.FromMilliseconds(250));

    private static async Task<T> WaitForAsync<T>(Func<T?> read, string what)
        where T : class
    {
        T? value = null;
        await Eventually.UntilAsync(
            () => Task.FromResult((value = read()) is not null),
            () => new TimeoutException($"{what} was not observed."),
            TimeSpan.FromSeconds(30), interval: TimeSpan.FromMilliseconds(250));
        return value!;
    }

    private async Task<List<Guid>> AttemptIdsForAsync(Guid productId)
    {
        using var scope = fixture.Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        return await db.CheckoutAttempts.AsNoTracking()
            .Where(a => a.Lines.Any(l => l.ProductId == productId))
            .Select(a => a.Id)
            .ToListAsync();
    }

    private async Task<int> PaymentCountAsync(IReadOnlyList<Guid> orderIds)
    {
        using var scope = fixture.Payments.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.Payments.AsNoTracking().CountAsync(p => orderIds.Contains(p.OrderId));
    }

    private async Task<(int OnHand, int Reserved)> StockAsync(Guid productId)
    {
        using var scope = fixture.Fulfillment.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FulfillmentDbContext>();
        var items = await db.InventoryItems.AsNoTracking().Where(i => i.ProductId == productId).ToListAsync();
        return (items.Sum(i => i.QuantityOnHand), items.Sum(i => i.QuantityReserved));
    }

    private async Task SetStockAsync(Guid locationId, Guid productId, int onHand)
    {
        using var scope = fixture.Fulfillment.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<InventoryService>()
            .SetStockAsync(TenantId, locationId, productId, null, onHand, default);
    }

    private async Task ReleaseHoldAsync(Guid holdId)
    {
        using var scope = fixture.Fulfillment.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<OrderHoldService>().ReleaseHoldAsync(TenantId, holdId, default);
    }

    private async Task<StockReservation?> ReservationAsync(Guid orderId)
    {
        using var scope = fixture.Fulfillment.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FulfillmentDbContext>();
        return await db.StockReservations.AsNoTracking().SingleOrDefaultAsync(r => r.OrderId == orderId);
    }

    private async Task<int> MovedAsync(Guid orderId, InventoryMovementType type)
    {
        using var scope = fixture.Fulfillment.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<FulfillmentDbContext>();
        return await db.InventoryMovements.AsNoTracking()
            .Where(m => m.ReferenceId == orderId && m.Type == type)
            .SumAsync(m => m.Quantity);
    }

    private async Task<bool> HasShipmentAsync(Guid orderId)
    {
        using var scope = fixture.Fulfillment.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<FulfillmentDbContext>().Shipments.AnyAsync(s => s.OrderId == orderId);
    }
}
