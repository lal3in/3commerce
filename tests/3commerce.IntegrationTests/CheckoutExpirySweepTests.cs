using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Contracts.Catalog;
using ThreeCommerce.Ordering.Domain;
using ThreeCommerce.Ordering.Infrastructure;
using ThreeCommerce.Ordering.Infrastructure.Sagas;
using ThreeCommerce.Ordering.Infrastructure.Scheduling;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// The durable checkout timeout (ADR-0073, audit A3 / messaging F1), against real Postgres + RabbitMQ. The
/// payment window's deadline is a column of the saga row and the checkout-expiry sweep fires it — so an
/// abandoned checkout is still cancelled (order + attempt Cancelled, coupon hold released) after the Ordering
/// host restarts in the window, which the old in-memory scheduled message could not survive. The sweep is
/// replica-safe (advisory lock), re-sends only after its resend interval, and never auto-cancels an attempt
/// that has no saga (that could be a paid order whose confirmation is still in flight).
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase3Collection.Name)]
public class CheckoutExpirySweepTests(Phase3Fixture fixture)
{
    private static readonly Guid TenantId = new("00000000-0000-0000-0000-000000000001");

    private sealed record CheckoutResponseDto(Guid OrderId, long GrossMinor, string? CouponCode = null);

    private sealed record StatusDto(Guid Id, string Status);

    [Fact]
    public async Task An_abandoned_checkout_is_timed_out_after_an_ordering_restart_and_its_coupon_released()
    {
        const string currency = "QXA"; // own currency: no other test's cart can pick up this store's coupon
        var storefrontId = await LiveStorefrontAsync(currency);
        await CouponAsync(storefrontId, currency, "LATER10");
        var productId = await fixture.SeedProductAsync(10_000, currency);

        Guid orderId;
        using (var shopper = NewShopper(storefrontId))
        {
            (await shopper.PostAsJsonAsync("/cart/items", new { productId, quantity = 1 })).EnsureSuccessStatusCode();
            var response = await shopper.PostAsJsonAsync("/checkout", new
            {
                email = "abandoned@example.com",
                shippingAddress = new { name = "B", line1 = "1 St", city = "Berlin", postcode = "10115", country = "DE" },
                couponCode = "LATER10",
            });
            response.EnsureSuccessStatusCode();
            var checkout = (await response.Content.ReadFromJsonAsync<CheckoutResponseDto>())!;
            Assert.Equal("LATER10", checkout.CouponCode);
            orderId = checkout.OrderId;
        }

        // The deadline is persisted WITH the saga — that is what makes the timeout durable.
        var saga = await WaitForSagaAsync(orderId);
        Assert.Equal(CheckoutExpirySweeper.AwaitingPaymentState, saga.CurrentState);
        Assert.Equal(saga.CreatedAt + CheckoutStateMachine.PaymentWindow, saga.ExpiresAt);
        Assert.Equal(PromotionRedemptionStatus.Reserved, await RedemptionStatusAsync(orderId));

        // Outage inside the payment window: the old in-memory timer would be gone with this host.
        await fixture.RestartOrderingAsync();

        // The window runs out (the deadline is moved into the past rather than waiting 30 minutes) and the
        // RESTARTED host's sweep fires the timeout.
        await RewindDeadlineAsync(orderId, TimeSpan.FromMinutes(1));
        var result = await SweepAsync(DateTimeOffset.UtcNow);
        Assert.True(result.LockAcquired);
        Assert.True(result.Expired >= 1);

        // The same compensation as the scheduled timeout always had: OrderCancelled → attempt (and any order)
        // Cancelled, the coupon hold released, the saga finalized.
        using (var client = fixture.Ordering.CreateClient())
        {
            await Eventually.UntilAsync(
                async () => (await client.GetFromJsonAsync<StatusDto>($"/orders/{orderId}/status"))?.Status == "Cancelled",
                () => new TimeoutException($"Order {orderId} was not cancelled by the expiry sweep."),
                TimeSpan.FromSeconds(30), interval: TimeSpan.FromMilliseconds(300));
        }

        await Eventually.UntilAsync(
            async () => await RedemptionStatusAsync(orderId) == PromotionRedemptionStatus.Released,
            () => new TimeoutException($"The coupon hold of {orderId} was not released."),
            TimeSpan.FromSeconds(20), interval: TimeSpan.FromMilliseconds(250));
        Assert.Equal(CheckoutAttemptStatus.Cancelled, await AttemptStatusAsync(orderId));
        Assert.Null(await FindSagaAsync(orderId));
        Assert.Equal(0, await fixture.TrialBalanceAsync());
    }

    [Fact]
    public async Task The_sweep_resends_an_expiry_only_after_the_resend_interval_and_counts_stuck_sagas()
    {
        // Two sagas past their deadline whose expiry was already sent: one a minute ago (still in flight — leave
        // it), one beyond the resend interval (the bus lost it or it faulted — send again).
        var now = DateTimeOffset.UtcNow;
        var recent = await InsertSagaAsync(expiresAt: now.AddMinutes(-20), sweptAt: now.AddMinutes(-1));
        var stale = await InsertSagaAsync(expiresAt: now.AddMinutes(-30), sweptAt: now - CheckoutExpirySweeper.ResendAfter - TimeSpan.FromMinutes(1));

        var result = await SweepAsync(now);

        Assert.True(result.LockAcquired);
        Assert.True(result.Stuck >= 1); // `stale`: its expiry was sent > the grace ago and it never moved (alertable)
        var untouched = await FindSagaAsync(recent);
        Assert.NotNull(untouched?.ExpirySweptAt);
        Assert.Equal(now.AddMinutes(-1), untouched.ExpirySweptAt.Value, TimeSpan.FromMilliseconds(1)); // not re-sent

        // `stale` was re-sent: the saga times out and is finalized.
        await Eventually.UntilAsync(
            async () => await FindSagaAsync(stale) is null,
            () => new TimeoutException($"Saga {stale} was not re-sent its expiry."),
            TimeSpan.FromSeconds(30), interval: TimeSpan.FromMilliseconds(250));
        Assert.NotNull(await FindSagaAsync(recent)); // not re-sent: still waiting
        await DeleteSagaAsync(recent);
    }

    [Fact]
    public async Task Only_one_replica_sweeps_at_a_time()
    {
        var due = await InsertSagaAsync(expiresAt: DateTimeOffset.UtcNow.AddMinutes(-2), sweptAt: null);

        // Another replica is mid-sweep: it holds the transaction-scoped advisory lock.
        using (var scope = fixture.Ordering.Services.CreateScope())
        {
            var other = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
            await using var tx = await other.Database.BeginTransactionAsync();
            Assert.True(await other.Database
                .SqlQuery<bool>($"SELECT pg_try_advisory_xact_lock(hashtext('ordering.checkout-expiry')) AS \"Value\"")
                .SingleAsync());

            var skipped = await SweepAsync(DateTimeOffset.UtcNow);
            Assert.False(skipped.LockAcquired);
            Assert.Null((await FindSagaAsync(due))?.ExpirySweptAt); // untouched
            await tx.RollbackAsync(); // the other replica finishes
        }

        var swept = await SweepAsync(DateTimeOffset.UtcNow);
        Assert.True(swept.LockAcquired);
        await Eventually.UntilAsync(
            async () => await FindSagaAsync(due) is null,
            () => new TimeoutException($"Saga {due} was not timed out once the lock was free."),
            TimeSpan.FromSeconds(30), interval: TimeSpan.FromMilliseconds(250));
    }

    [Fact]
    public async Task An_attempt_without_a_saga_is_reported_never_auto_cancelled()
    {
        // No saga = the saga already finished and its follow-up (possibly CheckoutCompleted: a PAID order) is not
        // applied yet. Cancelling it could cancel a paid order, so the sweep only counts it for an operator.
        var attemptId = Guid.CreateVersion7();
        using (var scope = fixture.Ordering.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
            db.CheckoutAttempts.Add(new CheckoutAttempt
            {
                Id = attemptId,
                TenantId = TenantId,
                StorefrontId = Guid.CreateVersion7(),
                Email = "orphan@example.test",
                Status = CheckoutAttemptStatus.AwaitingPayment,
                NetMinor = 1_000,
                GrossMinor = 1_000,
                Currency = "EUR",
                PaymentIntentId = $"pi_fake_{attemptId:N}",
                ShipName = "B",
                ShipLine1 = "1 St",
                ShipCity = "Berlin",
                ShipPostcode = "10115",
                ShipCountry = "DE",
                CreatedAt = DateTimeOffset.UtcNow.AddHours(-2),
            });
            await db.SaveChangesAsync();
        }

        var result = await SweepAsync(DateTimeOffset.UtcNow);

        Assert.True(result.OrphanAttempts >= 1);
        await Task.Delay(1_000); // nothing must be on its way to cancel it
        Assert.Equal(CheckoutAttemptStatus.AwaitingPayment, await AttemptStatusAsync(attemptId));

        using (var scope = fixture.Ordering.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
            await db.CheckoutAttempts.Where(a => a.Id == attemptId).ExecuteDeleteAsync(); // keep later counts clean
        }
    }

    // ---- helpers ---------------------------------------------------------------------------------------

    private async Task<CheckoutExpirySweepResult> SweepAsync(DateTimeOffset now)
    {
        using var scope = fixture.Ordering.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<CheckoutExpirySweeper>().SweepAsync(now, CancellationToken.None);
    }

    private async Task<Guid> InsertSagaAsync(DateTimeOffset expiresAt, DateTimeOffset? sweptAt)
    {
        var id = Guid.CreateVersion7();
        using var scope = fixture.Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        db.CheckoutStates.Add(new CheckoutState
        {
            CorrelationId = id,
            CurrentState = CheckoutExpirySweeper.AwaitingPaymentState,
            PaymentIntentId = $"pi_fake_{id:N}",
            AmountMinor = 1_000,
            Currency = "EUR",
            Email = "sweep@example.test",
            CreatedAt = expiresAt - CheckoutStateMachine.PaymentWindow,
            ExpiresAt = expiresAt,
            ExpirySweptAt = sweptAt,
        });
        await db.SaveChangesAsync();
        return id;
    }

    private async Task<CheckoutState?> FindSagaAsync(Guid orderId)
    {
        using var scope = fixture.Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        return await db.CheckoutStates.AsNoTracking().SingleOrDefaultAsync(s => s.CorrelationId == orderId);
    }

    private async Task DeleteSagaAsync(Guid orderId)
    {
        using var scope = fixture.Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        await db.CheckoutStates.Where(s => s.CorrelationId == orderId).ExecuteDeleteAsync();
    }

    private async Task<CheckoutState> WaitForSagaAsync(Guid orderId)
    {
        CheckoutState? saga = null;
        await Eventually.UntilAsync(
            async () => (saga = await FindSagaAsync(orderId)) is not null,
            () => new TimeoutException($"Checkout saga for {orderId} did not start."),
            TimeSpan.FromSeconds(20), interval: TimeSpan.FromMilliseconds(250));
        return saga!;
    }

    private async Task RewindDeadlineAsync(Guid orderId, TimeSpan overdueBy)
    {
        using var scope = fixture.Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        var deadline = DateTimeOffset.UtcNow - overdueBy;
        await db.CheckoutStates.Where(s => s.CorrelationId == orderId)
            .ExecuteUpdateAsync(u => u.SetProperty(s => s.ExpiresAt, deadline));
    }

    private async Task<CheckoutAttemptStatus?> AttemptStatusAsync(Guid orderId)
    {
        using var scope = fixture.Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        return (await db.CheckoutAttempts.AsNoTracking().SingleOrDefaultAsync(a => a.Id == orderId))?.Status;
    }

    private async Task<PromotionRedemptionStatus?> RedemptionStatusAsync(Guid orderId)
    {
        using var scope = fixture.Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        return (await db.PromotionRedemptions.AsNoTracking().FirstOrDefaultAsync(r => r.OrderId == orderId))?.Status;
    }

    private HttpClient NewShopper(Guid storefrontId)
    {
        var client = fixture.Ordering.CreateClient();
        client.DefaultRequestHeaders.Add("X-3C-Storefront-Id", storefrontId.ToString());
        return client;
    }

    private async Task<Guid> LiveStorefrontAsync(string currency)
    {
        var storefrontId = Guid.CreateVersion7();
        await fixture.PublishAsync(new StorefrontConfigChanged(
            storefrontId, TenantId, $"Expiry Store {currency}", currency, 0, IsLive: true, TaxInclusive: false, DiscountBps: 0, Visibility: 4));
        await Eventually.UntilAsync(
            async () =>
            {
                using var scope = fixture.Ordering.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
                return await db.StorefrontTaxCopies.AsNoTracking().AnyAsync(c => c.StorefrontId == storefrontId && c.IsLive);
            },
            () => new TimeoutException($"Storefront {storefrontId} did not project."),
            TimeSpan.FromSeconds(20));
        return storefrontId;
    }

    private async Task CouponAsync(Guid storefrontId, string currency, string code)
    {
        var promotionId = Guid.CreateVersion7();
        await fixture.PublishAsync(new PromotionChanged(
            promotionId, TenantId, storefrontId, $"Coupon {code}", currency,
            PromotionScopeKind.Storefront, ProductId: null,
            MinimumAmountMinor: 0, MinimumQuantity: 0,
            GrantsFreeShipping: false, PercentOff: 10, DiscountAmountMinor: 0,
            Combinable: false, Active: true, ActiveFrom: null, ActiveUntil: null,
            Code: code, MaxRedemptions: null, MaxRedemptionsPerCustomer: null));
        await Eventually.UntilAsync(
            async () =>
            {
                using var scope = fixture.Ordering.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
                return (await db.PromotionCopies.AsNoTracking().FirstOrDefaultAsync(p => p.PromotionId == promotionId))?.Code == code;
            },
            () => new TimeoutException($"Coupon promotion {promotionId} ({code}) did not project."),
            TimeSpan.FromSeconds(20));
    }
}
