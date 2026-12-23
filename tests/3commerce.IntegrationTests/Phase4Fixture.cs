using System.Security.Cryptography;
using MassTransit;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using ThreeCommerce.Entitlement.Infrastructure;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Infrastructure;
using ThreeCommerce.Support.Domain;
using ThreeCommerce.Support.Infrastructure;
using ThreeCommerce.Usage.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Operations infra: Support, Payments and Fulfillment hosts on a shared RabbitMQ so the
/// RMA saga can drive the Phase-3 refund path end to end. Fake payment provider (no keys).
/// </summary>
public sealed class Phase4Fixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:18")
        .WithCommand("-c", "max_connections=400").Build();
    private readonly RabbitMqContainer _rabbitMq = new RabbitMqBuilder("rabbitmq:4").Build();
    private readonly ECDsa _ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly JsonWebTokenHandler _jwt = new();
    // Every host CreateFactory builds; teardown fails if one is left running (TestHostTracker).
    private readonly TestHostTracker _hosts = new();
    private IBusControl? _publishBus;

    public string RabbitMqUri { get; private set; } = string.Empty;
    private string PublicKeyPem => _ecdsa.ExportSubjectPublicKeyInfoPem();

    public WebApplicationFactory<ThreeCommerce.Support.Api.IApiMarker> Support { get; private set; } = null!;
    public WebApplicationFactory<ThreeCommerce.Payments.Api.IApiMarker> Payments { get; private set; } = null!;
    public WebApplicationFactory<ThreeCommerce.Fulfillment.Api.IApiMarker> Fulfillment { get; private set; } = null!;
    public WebApplicationFactory<ThreeCommerce.Entitlement.Api.IApiMarker> Entitlement { get; private set; } = null!;
    public WebApplicationFactory<ThreeCommerce.Usage.Api.IApiMarker> Usage { get; private set; } = null!;
    public WebApplicationFactory<ThreeCommerce.Marketing.Api.IApiMarker> Marketing { get; private set; } = null!;
    public WebApplicationFactory<ThreeCommerce.Audit.Api.IApiMarker> Audit { get; private set; } = null!;

    // Shares the one RabbitMQ container with Payments + Fulfillment, so a real readiness event published
    // by those services (through the EF bus outbox) is delivered to Catalog's readiness consumers.
    public WebApplicationFactory<ThreeCommerce.Catalog.Api.IApiMarker> Catalog { get; private set; } = null!;

    private WebApplicationFactory<ThreeCommerce.Identity.Api.IApiMarker>? _identity;
    private Guid _refundAdminUserId;

    /// <summary>
    /// Identity — the PDP the refund endpoints ask (refund_permission_enforcement): every service host here routes its
    /// PolicyDecisionClient to it (<see cref="PdpTestSupport.RoutePdpTo"/>). Created when the refund admin is seeded.
    /// </summary>
    public WebApplicationFactory<ThreeCommerce.Identity.Api.IApiMarker> Identity =>
        _identity ??= CreateFactory<ThreeCommerce.Identity.Api.IApiMarker, ThreeCommerce.Identity.Infrastructure.IdentityDbContext>("identity_db");

    /// <summary>
    /// Claims of a bootstrap-shaped admin (MasterGlobal principal + Administrator role, seeded at start-up): the
    /// caller every refund-issuing test uses, since the admin role claim alone no longer refunds.
    /// </summary>
    public string RefundAdminClaims() => MintInternalClaims(_refundAdminUserId, "admin", platformAdmin: true);

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _rabbitMq.StartAsync());
        RabbitMqUri = _rabbitMq.GetConnectionString();
        await _postgres.ExecScriptAsync("CREATE DATABASE support_db;");
        await _postgres.ExecScriptAsync("CREATE DATABASE payments_db;");
        await _postgres.ExecScriptAsync("CREATE DATABASE fulfillment_db;");
        await _postgres.ExecScriptAsync("CREATE DATABASE entitlement_db;");
        await _postgres.ExecScriptAsync("CREATE DATABASE usage_db;");
        await _postgres.ExecScriptAsync("CREATE DATABASE marketing_db;");
        await _postgres.ExecScriptAsync("CREATE DATABASE audit_db;");
        await _postgres.ExecScriptAsync("CREATE DATABASE catalog_db;");
        // Catalog migrations need citext + pg_trgm (product search) — provision them before migrating.
        await ExecInDbAsync("catalog_db", "CREATE EXTENSION IF NOT EXISTS citext; CREATE EXTENSION IF NOT EXISTS pg_trgm;");
        // Identity (the PDP) is started lazily (see Identity); its migrations need citext.
        await _postgres.ExecScriptAsync("CREATE DATABASE identity_db;");
        await ExecInDbAsync("identity_db", "CREATE EXTENSION IF NOT EXISTS citext;");

        Support = CreateFactory<ThreeCommerce.Support.Api.IApiMarker, ThreeCommerce.Support.Infrastructure.SupportDbContext>("support_db");
        Payments = CreateFactory<ThreeCommerce.Payments.Api.IApiMarker, PaymentsDbContext>("payments_db");
        Fulfillment = CreateFactory<ThreeCommerce.Fulfillment.Api.IApiMarker, ThreeCommerce.Fulfillment.Infrastructure.FulfillmentDbContext>("fulfillment_db");
        Entitlement = CreateFactory<ThreeCommerce.Entitlement.Api.IApiMarker, EntitlementDbContext>("entitlement_db");
        Usage = CreateFactory<ThreeCommerce.Usage.Api.IApiMarker, UsageDbContext>("usage_db");
        Marketing = CreateFactory<ThreeCommerce.Marketing.Api.IApiMarker, ThreeCommerce.Marketing.Infrastructure.MarketingDbContext>("marketing_db");
        Audit = CreateFactory<ThreeCommerce.Audit.Api.IApiMarker, ThreeCommerce.Audit.Infrastructure.AuditDbContext>("audit_db");
        Catalog = CreateFactory<ThreeCommerce.Catalog.Api.IApiMarker, ThreeCommerce.Catalog.Infrastructure.CatalogDbContext>("catalog_db");

        _refundAdminUserId = await PdpTestSupport.SeedStaffUserAsync(Identity, "admin", platformAdmin: true);

        // Direct publisher (bypasses the EF bus outbox, which only delivers on SaveChanges).
        _publishBus = Bus.Factory.CreateUsingRabbitMq(cfg => cfg.Host(new Uri(RabbitMqUri)));
        await _publishBus.StartAsync();
    }

    /// <summary>Publishes straight to the broker (no outbox), for tests standing in for another service.</summary>
    public Task PublishAsync<T>(T message) where T : class => _publishBus!.Publish(message);

    public async Task DisposeAsync()
    {
        string? leaked;
        try
        {
            if (_publishBus is not null)
            {
                await _publishBus.StopAsync();
            }

            await Support.DisposeAsync();
            await Payments.DisposeAsync();
            await Fulfillment.DisposeAsync();
            await Entitlement.DisposeAsync();
            await Usage.DisposeAsync();
            await Marketing.DisposeAsync();
            await Audit.DisposeAsync();
            await Catalog.DisposeAsync();
            if (_identity is not null)
            {
                await _identity.DisposeAsync();
            }

            leaked = await _hosts.DisposeLeakedAsync();
        }
        finally
        {
            _ecdsa.Dispose();
            await Task.WhenAll(_postgres.DisposeAsync().AsTask(), _rabbitMq.DisposeAsync().AsTask());
        }

        TestHostTracker.ThrowIfLeaked(leaked);
    }

    public string Claims(string role) => MintInternalClaims(Guid.CreateVersion7(), role);

    /// <summary>
    /// The customer every <see cref="SeedOrderSnapshotAsync"/> order belongs to — Support's order-scoped customer
    /// endpoints serve only the order's owner (ADR-0018 amendment 2026-11-27), so a test that drives them as the
    /// customer authenticates with <see cref="CustomerClaims"/>.
    /// </summary>
    public Guid CustomerUserId { get; } = Guid.CreateVersion7();

    /// <summary>Internal claims of <see cref="CustomerUserId"/>, the owner of the seeded order snapshots.</summary>
    public string CustomerClaims() => MintInternalClaims(CustomerUserId, "customer");

    /// <summary>Mints the ES256 internal-claims JWT a service expects, optionally with email/tenant (mt7_6 "/me").</summary>
    public string MintInternalClaims(Guid userId, string role, string? email = null, string? tenantId = null, StepUpClaims? stepUp = null,
        bool platformAdmin = false, bool emailVerified = true)
    {
        var claims = new Dictionary<string, object>
        {
            ["sub"] = userId.ToString(),
            ["role"] = role,
            ["sid"] = Guid.NewGuid().ToString(),
            ["tenant"] = tenantId ?? "00000000-0000-0000-0000-000000000001",
            // What the gateway mints from the user's EmailVerified (audit F-C, ADR-0099): email-keyed /me surfaces need "true".
            ["email_verified"] = emailVerified ? "true" : "false",
        };
        // A freshly stepped-up operator unless the test says otherwise (ADR-0085).
        (stepUp ?? StepUpClaims.Fresh).AddTo(claims);
        if (!string.IsNullOrWhiteSpace(email))
        {
            claims["email"] = email;
        }

        // Platform staff (audit D3, ADR-0093): what the gateway mints from Principal.IsPlatformAdmin.
        if (platformAdmin)
        {
            claims["platform_admin"] = "true";
        }

        return _jwt.CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "3commerce-gateway",
            Audience = "3commerce-internal",
            IssuedAt = DateTime.UtcNow,
            Expires = DateTime.UtcNow.AddMinutes(5),
            SigningCredentials = new SigningCredentials(new ECDsaSecurityKey(_ecdsa), SecurityAlgorithms.EcdsaSha256),
            Claims = claims,
        });
    }

    /// <summary>The seeded default tenant: the tenant every fixture-minted operator acts for unless a test says otherwise.</summary>
    public static readonly Guid DefaultTenantId = Guid.Parse("00000000-0000-0000-0000-000000000001");

    /// <summary>Seeds a captured payment so the refund path has something to reverse (<paramref name="shippingMinor"/> = the
    /// shipping income the sale booked, net of its tax — ADR-0077). It belongs to <paramref name="tenantId"/> (default: the
    /// seeded default tenant, the fixture operators' own) — the admin refund endpoint only reaches the caller's tenant's
    /// payments (ADR-0091).</summary>
    public async Task SeedSucceededPaymentAsync(Guid orderId, long grossMinor, long taxMinor, long shippingMinor = 0, Guid? tenantId = null)
    {
        using var scope = Payments.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        db.Payments.Add(new Payment
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId ?? DefaultTenantId,
            OrderId = orderId,
            PaymentIntentId = $"pi_seed_{orderId:N}",
            AmountMinor = grossMinor,
            TaxMinor = taxMinor,
            ShippingMinor = shippingMinor,
            Currency = "EUR",
            Status = PaymentStatus.Succeeded,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>Seeds a settled usage charge's own payment (kind UsageCharge, no order), refundable by its <paramref name="chargeReference"/>.</summary>
    public async Task SeedChargePaymentAsync(string chargeReference, long grossMinor, Guid? tenantId = null)
    {
        using var scope = Payments.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        db.Payments.Add(new Payment
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId ?? DefaultTenantId,
            Kind = PaymentKind.UsageCharge,
            ChargeReference = chargeReference,
            PaymentIntentId = $"pi_seed_{Guid.NewGuid():N}",
            AmountMinor = grossMinor,
            Currency = "EUR",
            Status = PaymentStatus.Succeeded,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Seeds the Support order read-copy (BL-8) directly, the way OrderSnapshotConsumer would
    /// from OrderConfirmed. The RMA endpoint derives the refund amount from this snapshot.
    /// With no explicit lines, a single line priced at the gross is added.
    /// <para>
    /// Each line carries its allocated share of the order's discount (rma_disc): the listed
    /// <c>UnitPriceMinor</c> is NOT the refund basis on a discounted order.
    /// </para>
    /// </summary>
    public Task SeedOrderSnapshotAsync(
        Guid orderId, long grossMinor, string email = "buyer@example.com",
        params (Guid ProductId, string Title, long UnitPriceMinor, int Quantity, long DiscountMinor)[] lines) =>
        SeedOwnedOrderSnapshotAsync(orderId, CustomerUserId, grossMinor, email, lines);

    /// <summary>As <see cref="SeedOrderSnapshotAsync"/>, owned by <paramref name="ownerId"/> — <c>null</c> = a guest /
    /// not-yet-backfilled snapshot, which the customer endpoints must refuse.</summary>
    public async Task SeedOwnedOrderSnapshotAsync(
        Guid orderId, Guid? ownerId, long grossMinor, string email = "buyer@example.com",
        params (Guid ProductId, string Title, long UnitPriceMinor, int Quantity, long DiscountMinor)[] lines)
    {
        using var scope = Support.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SupportDbContext>();
        if (await db.OrderSnapshots.AnyAsync(o => o.OrderId == orderId))
        {
            return;
        }

        var effective = lines.Length > 0
            ? lines
            : [(Guid.CreateVersion7(), "Item", grossMinor, 1, 0L)];

        db.OrderSnapshots.Add(new OrderSnapshot
        {
            OrderId = orderId,
            Email = email,
            UserId = ownerId,
            GrossMinor = grossMinor,
            Currency = "EUR",
            Lines = effective.Select(l => new OrderSnapshotLine
            {
                Id = Guid.CreateVersion7(),
                OrderId = orderId,
                ProductId = l.ProductId,
                Title = l.Title,
                UnitPriceMinor = l.UnitPriceMinor,
                DiscountMinor = l.DiscountMinor,
                Quantity = l.Quantity,
            }).ToList(),
        });
        await db.SaveChangesAsync();
    }

    public async Task<long> PaymentsTrialBalanceAsync()
    {
        using var scope = Payments.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.JournalLines.SumAsync(l => l.DebitMinor) - await db.JournalLines.SumAsync(l => l.CreditMinor);
    }

    private WebApplicationFactory<TMarker> CreateFactory<TMarker, TDbContext>(string database)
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
            builder.UseSetting("ConnectionStrings:Database", connectionString);
            builder.UseSetting("ConnectionStrings:RabbitMq", RabbitMqUri);
            builder.UseSetting("InternalAuth:PublicKey", PublicKeyPem);
            builder.UseSetting("Stripe:SecretKey", string.Empty);
            builder.UseSetting("Scheduling:Enabled", "false");
            // Identity: no dev admin seeding (tests seed their own staff users).
            builder.UseSetting("Identity:SeedAdmin:Email", string.Empty);
            // Host start waits for the bus, so a disposed factory can't leave a zombie consumer on the
            // shared broker (TestBusHosting).
            builder.ConfigureServices(services => services.AddTestBusHosting(tracked));
            // Refund endpoints ask the PDP — the in-process Identity host (refund_permission_enforcement).
            PdpTestSupport.RoutePdpTo(builder, () => Identity);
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

    /// <summary>Creates an empty database in the shared container and returns its connection string (a migration test's scratch DB).</summary>
    public async Task<string> CreateScratchDatabaseAsync(string database)
    {
        await _postgres.ExecScriptAsync($"CREATE DATABASE {database};");
        return new Npgsql.NpgsqlConnectionStringBuilder(
            _postgres.GetConnectionString().Replace("Database=postgres", $"Database={database}", StringComparison.Ordinal))
        {
            MaxPoolSize = 5,
            MinPoolSize = 0,
        }.ConnectionString;
    }

    private async Task ExecInDbAsync(string database, string sql)
    {
        // ExecScriptAsync runs against the default db; use psql -d to target another.
        var result = await _postgres.ExecAsync(["psql", "-U", "postgres", "-d", database, "-c", sql]);
        if (result.ExitCode != 0)
        {
            throw new InvalidOperationException($"Setup SQL failed on {database}: {result.Stderr}");
        }
    }
}
