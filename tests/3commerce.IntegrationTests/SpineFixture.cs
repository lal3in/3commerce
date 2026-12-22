using Microsoft.AspNetCore.Hosting;
using System.Collections.Concurrent;
using MassTransit;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using ThreeCommerce.BuildingBlocks.Contracts.Ping;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Shared infra for spine tests: one Postgres (with catalog_db + ordering_db),
/// one RabbitMQ, factory helpers, and a test-side listener collecting every PongResponded.
/// </summary>
public sealed class SpineFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18")
        .WithCommand("-c", "max_connections=400").Build();
    private readonly RabbitMqContainer _rabbitMq = new RabbitMqBuilder("rabbitmq:4").Build();
    // Every host CreateFactory builds; teardown fails if a test left one running (TestHostTracker).
    private readonly TestHostTracker _hosts = new();
    private IBusControl? _listenerBus;

    public ConcurrentBag<PongResponded> Pongs { get; } = [];

    public string RabbitMqUri { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _rabbitMq.StartAsync());

        await _postgres.ExecScriptAsync("CREATE DATABASE catalog_db;");
        await _postgres.ExecScriptAsync("CREATE DATABASE ordering_db;");
        // Catalog's SearchSchema migration needs pg_trgm (init script does this in real infra).
        await ExecInDbAsync("catalog_db", "CREATE EXTENSION IF NOT EXISTS citext; CREATE EXTENSION IF NOT EXISTS pg_trgm;");

        RabbitMqUri = _rabbitMq.GetConnectionString();

        var pongs = Pongs;
        _listenerBus = Bus.Factory.CreateUsingRabbitMq(cfg =>
        {
            cfg.Host(new Uri(RabbitMqUri));
            cfg.ReceiveEndpoint($"spine-test-listener-{Guid.NewGuid():N}", endpoint =>
            {
                endpoint.Handler<PongResponded>(context =>
                {
                    pongs.Add(context.Message);
                    return Task.CompletedTask;
                });
            });
        });
        await _listenerBus.StartAsync();
    }

    public async Task DisposeAsync()
    {
        string? leaked;
        try
        {
            if (_listenerBus is not null)
            {
                await _listenerBus.StopAsync();
            }

            leaked = await _hosts.DisposeLeakedAsync();
        }
        finally
        {
            await Task.WhenAll(_postgres.DisposeAsync().AsTask(), _rabbitMq.DisposeAsync().AsTask());
        }

        TestHostTracker.ThrowIfLeaked(leaked);
    }

    public WebApplicationFactory<ThreeCommerce.Catalog.Api.IApiMarker> CreateCatalogFactory(string? environment = null) =>
        CreateFactory<ThreeCommerce.Catalog.Api.IApiMarker, ThreeCommerce.Catalog.Infrastructure.CatalogDbContext>("catalog_db", environment);

    public WebApplicationFactory<ThreeCommerce.Ordering.Api.IApiMarker> CreateOrderingFactory() =>
        CreateFactory<ThreeCommerce.Ordering.Api.IApiMarker, ThreeCommerce.Ordering.Infrastructure.OrderingDbContext>("ordering_db");

    private WebApplicationFactory<TMarker> CreateFactory<TMarker, TDbContext>(string database, string? environment = null)
        where TMarker : class
        where TDbContext : DbContext
    {
        // Cap each factory's pool so the many per-test factories can't exhaust the shared container's
        // connections ("53300: too many clients" flake); MinPoolSize 0 releases idle connections promptly.
        var connectionString = new Npgsql.NpgsqlConnectionStringBuilder(
            _postgres.GetConnectionString().Replace("Database=postgres", $"Database={database}", StringComparison.Ordinal))
        {
            MaxPoolSize = 10,
            MinPoolSize = 0,
        }.ConnectionString;

        var tracked = _hosts.Register<TMarker>();
        var factory = new WebApplicationFactory<TMarker>().WithWebHostBuilder(builder =>
        {
            if (environment is not null)
            {
                builder.UseEnvironment(environment);
            }

            builder.UseSetting("ConnectionStrings:Database", connectionString);
            builder.UseSetting("ConnectionStrings:RabbitMq", RabbitMqUri);
            // No Quartz job scheduler, as in every other fixture: since ADR-0073 Ordering hosts the checkout-expiry job,
            // and Quartz's DI integration binds its process-global LogProvider to THIS host's ILoggerFactory — the
            // next Ordering host then dies with ObjectDisposedException('LoggerFactory') once SpineTests disposes this one.
            builder.UseSetting("Scheduling:Enabled", "false");
            // Host start waits for the bus. SpineTests creates Ordering and disposes it right away to declare
            // its durable queue, and without the wait that left a zombie consumer on the queue (TestBusHosting).
            builder.ConfigureServices(services => services.AddTestBusHosting(tracked));
        });

        tracked.Factory = factory;
        try
        {
            using var scope = factory.Services.CreateScope();
            scope.ServiceProvider.GetRequiredService<TDbContext>().Database.Migrate();
        }
        catch
        {
            factory.Dispose();
            throw;
        }

        return factory;
    }

    public async Task<PongResponded> WaitForPongAsync(Guid pingId, TimeSpan timeout)
    {
        PongResponded? match = null;
        await Eventually.UntilAsync(
            () =>
            {
                match = Pongs.FirstOrDefault(p => p.PingId == pingId);
                return Task.FromResult(match is not null);
            },
            () => new TimeoutException($"No PongResponded for {pingId} within {timeout}."),
            timeout,
            TimeSpan.FromMilliseconds(250));
        return match!;
    }

    private async Task ExecInDbAsync(string database, string sql)
    {
        var result = await _postgres.ExecAsync(["psql", "-U", "postgres", "-d", database, "-c", sql]);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Setup SQL failed on {database}: {result.Stderr}");
        }
    }
}
