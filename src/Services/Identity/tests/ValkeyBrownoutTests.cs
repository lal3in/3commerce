using System.Reflection;
using Microsoft.Extensions.Options;
using StackExchange.Redis;
using ThreeCommerce.BuildingBlocks.Infrastructure.Redis;
using ThreeCommerce.Identity.Domain;
using ThreeCommerce.Identity.Infrastructure.Sessions;

namespace ThreeCommerce.Identity.Tests;

/// <summary>
/// Audit F13 / ADR-0044: a Valkey brownout surfaces as <see cref="RedisTimeoutException"/>, which derives from
/// <see cref="TimeoutException"/> (NOT <see cref="RedisException"/>). Every fast-path must treat it as an outage:
/// session cache -> miss (Postgres), rate limiter -> Unavailable (outage policy), dedupe -> not processed (DB inbox).
/// </summary>
public class ValkeyBrownoutTests
{
    private static RedisTimeoutException Timeout() => new(CommandFlags.None, "Timeout awaiting response", CommandStatus.Unknown);

    public class ThrowingDb : DispatchProxy
    {
        public Exception? Error;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => throw Error!;
    }

    private sealed class FakeConnection(IDatabase db) : IRedisConnection
    {
        public bool IsConfigured => true;
        public bool IsAvailable => true;
        public IConnectionMultiplexer? Multiplexer => null;
        public IDatabase? Database => db;
    }

    private static FakeConnection Brownout(Exception? error = null)
    {
        var proxy = DispatchProxy.Create<IDatabase, ThrowingDb>();
        ((ThrowingDb)(object)proxy).Error = error ?? Timeout();
        return new FakeConnection(proxy);
    }

    [Fact]
    public void Timeout_is_not_a_RedisException_but_is_an_outage()
    {
        Assert.False(typeof(RedisException).IsAssignableFrom(typeof(RedisTimeoutException)));
        Assert.True(RedisMetrics.IsOutage(Timeout()));
        Assert.True(RedisMetrics.IsOutage(new RedisConnectionException(ConnectionFailureType.SocketFailure, CommandFlags.None, "x", null, CommandStatus.Unknown)));
        Assert.False(RedisMetrics.IsOutage(new InvalidOperationException()));
    }

    [Fact]
    public async Task Session_cache_falls_back_on_timeout_for_every_operation()
    {
        var cache = new RedisSessionCache(Brownout(), Options.Create(new SessionCacheOptions { Enabled = true }));
        var info = new SessionInfo(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "customer", "a@b.c", DateTimeOffset.UtcNow.AddHours(1));

        Assert.Null(await cache.GetAsync("h", default));
        await cache.SetAsync("h", info, default);
        await cache.InvalidateTokenAsync("h", info.UserId, default);
        await cache.InvalidateUserAsync(info.UserId, default);
    }

    [Fact]
    public async Task Rate_limiter_reports_unavailable_on_timeout()
    {
        var store = new RedisRateLimitStore(Brownout());

        Assert.Equal(RateLimitOutcome.Unavailable, await store.TryAcquireAsync("k", 5, TimeSpan.FromMinutes(1), default));
    }

    [Fact]
    public async Task Dedupe_store_reports_not_processed_on_timeout()
    {
        var store = new RedisDedupeStore(Brownout());

        Assert.False(await store.IsProcessedAsync("webhook:evt_1", default));
        await store.MarkProcessedAsync("webhook:evt_1", TimeSpan.FromMinutes(1), default);
    }
}
