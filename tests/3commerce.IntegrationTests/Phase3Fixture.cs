using System.Net.Http.Json;
using System.Security.Cryptography;
using MassTransit;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Testcontainers.PostgreSql;
using Testcontainers.RabbitMq;
using ThreeCommerce.BuildingBlocks.Contracts.Catalog;
using ThreeCommerce.BuildingBlocks.Contracts.Entity;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.Ordering.Domain;
using ThreeCommerce.Ordering.Infrastructure;
using ThreeCommerce.Payments.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Money-flow infra: one Postgres (ordering_db + payments_db), one RabbitMQ shared by the
/// Ordering and Payments hosts so the cross-service checkout request/response and saga work.
/// No Stripe keys → Payments uses the deterministic FakePaymentProvider.
/// </summary>
public sealed class Phase3Fixture : IAsyncLifetime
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

    /// <summary>Mints an internal-claims JWT (as the gateway would) so tests can call admin endpoints.</summary>
    public string MintInternalClaims(Guid userId, string role, string? email = null, bool emailVerified = false, Guid? supplierEntity = null, StepUpClaims? stepUp = null,
        Guid? tenantId = null, bool platformAdmin = false)
    {
        var claims = new Dictionary<string, object>
        {
            ["sub"] = userId.ToString(),
            ["role"] = role,
            ["sid"] = Guid.NewGuid().ToString(),
            ["tenant"] = (tenantId ?? new Guid("00000000-0000-0000-0000-000000000001")).ToString(),
            ["email_verified"] = emailVerified ? "true" : "false",
        };
        // A freshly stepped-up operator unless the test says otherwise (ADR-0085).
        (stepUp ?? StepUpClaims.Fresh).AddTo(claims);
        if (!string.IsNullOrWhiteSpace(email))
        {
            claims["email"] = email;
        }

        // Supplier-portal logins carry the supplier entity they are scoped to (self-scope guard).
        if (supplierEntity is { } se)
        {
            claims["supplier_entity"] = se.ToString();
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

    /// <summary>
    /// Seeds a product whose offer projects as a <see cref="PricingModel.Subscription"/> copy, so a cart line
    /// resolves to <c>BillingMode.Recurring</c> at checkout (drives the verified-member subscription gate).
    /// </summary>
    public async Task<Guid> SeedRecurringProductAsync(long priceMinor, string currency = "EUR", bool approved = true)
    {
        var productId = await SeedProductAsync(priceMinor, currency);
        var supplierId = Guid.CreateVersion7();
        // DECISION A: the supplier must be approved for the offer to count at checkout (approve by default).
        if (approved)
        {
            await ApproveSupplierAsync(supplierId);
        }

        await PublishAsync(new OfferChanged(
            OfferId: Guid.CreateVersion7(),
            TenantId: new Guid("00000000-0000-0000-0000-000000000001"),
            ProductId: productId,
            VariantId: null,
            SupplierId: supplierId,
            SupplyCategory: SupplyCategory.Digital,
            FulfilmentType: FulfilmentType.DigitalDownload,
            PricingModel: PricingModel.Subscription,
            BillingPeriod: BillingPeriod.Monthly,
            Priority: 0,
            Active: true,
            SupplierCostMinor: 0,
            Currency: currency));

        await Eventually.UntilAsync(
            async () =>
            {
                using var scope = Ordering.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
                return await db.OfferCopies.AnyAsync(o => o.ProductId == productId && o.PricingModel == PricingModel.Subscription);
            },
            () => new TimeoutException($"Recurring OfferCopy for product {productId} did not project."),
            TimeSpan.FromSeconds(20));
        return productId;
    }

    public WebApplicationFactory<ThreeCommerce.Ordering.Api.IApiMarker> Ordering { get; private set; } = null!;
    public WebApplicationFactory<ThreeCommerce.Payments.Api.IApiMarker> Payments { get; private set; } = null!;

    private WebApplicationFactory<ThreeCommerce.Catalog.Api.IApiMarker>? _catalog;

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

    /// <summary>
    /// A Catalog host on the SAME broker as Ordering, created on first use: its admin endpoints publish
    /// ProductUpserted / OfferChanged through the real EF outbox into Ordering's projections, and it consumes
    /// SupplierApprovalChanged itself — so a test can ask Catalog's storefront listing and Ordering's
    /// checkout the same question about the same offers (ADR-0059). Pool-capped like every factory here.
    /// </summary>
    public WebApplicationFactory<ThreeCommerce.Catalog.Api.IApiMarker> Catalog =>
        _catalog ??= CreateFactory<ThreeCommerce.Catalog.Api.IApiMarker, ThreeCommerce.Catalog.Infrastructure.CatalogDbContext>("catalog_db");

    private WebApplicationFactory<ThreeCommerce.Fulfillment.Api.IApiMarker>? _fulfillment;

    /// <summary>
    /// A Fulfillment host on the SAME broker as Ordering, created on first use: it records shipping quotes
    /// (<c>POST /shipping/quote</c>) and answers checkout's <c>ResolveShippingQuote</c> (ADR-0071), so a test charges
    /// shipping exactly the way production does — from a quote Fulfillment recorded, never a client amount.
    /// </summary>
    public WebApplicationFactory<ThreeCommerce.Fulfillment.Api.IApiMarker> Fulfillment =>
        _fulfillment ??= CreateFactory<ThreeCommerce.Fulfillment.Api.IApiMarker, ThreeCommerce.Fulfillment.Infrastructure.FulfillmentDbContext>("fulfillment_db");

    /// <summary>
    /// Records a shipping quote in Fulfillment's own table — what Fulfillment's <c>QuoteShipping</c> consumer writes for
    /// <c>POST /cart/shipping-quotes</c> — with a chosen amount, currency, destination and expiry, and returns its id for
    /// checkout's <c>selectedShippingQuoteId</c>. The quote is tied to the CURRENT contents of <paramref name="cartOf"/>'s
    /// cart (ADR-0080: checkout charges a quote only for the cart it was asked for), read through <c>GET /cart</c> with
    /// that shopper's cookies; null = no cart signature, a quote checkout refuses (30). The default storefront is
    /// <see cref="DefaultStorefrontId"/>: what a request with no store header is attributed to.
    /// </summary>
    public async Task<Guid> SeedShippingQuoteAsync(
        long amountMinor, string currency = "EUR", Guid? storefrontId = null, string country = "DE", string postcode = "10115",
        DateTimeOffset? expiresAt = null, HttpClient? cartOf = null)
    {
        var tenantId = new Guid("00000000-0000-0000-0000-000000000001");
        var now = DateTimeOffset.UtcNow;
        var quote = ThreeCommerce.Fulfillment.Domain.Carriers.ShippingQuote.From(
            tenantId, storefrontId ?? DefaultStorefrontId,
            new ThreeCommerce.Fulfillment.Domain.Carriers.CarrierRate(
                ThreeCommerce.Fulfillment.Domain.CarrierCode.Fake, "standard", "Fake Standard", amountMinor, currency, 4),
            new ThreeCommerce.Fulfillment.Domain.Carriers.ShipAddress("B", "1 St", "Berlin", postcode, country),
            now, expiresAt ?? now.AddMinutes(30),
            cartOf is null ? null : await CartSignatureAsync(cartOf));
        using var scope = Fulfillment.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ThreeCommerce.Fulfillment.Infrastructure.FulfillmentDbContext>();
        db.ShippingQuotes.Add(quote);
        await db.SaveChangesAsync();
        return quote.Id;
    }

    /// <summary>The ADR-0080 signature of <paramref name="shopper"/>'s cart as it is now (what checkout compares a quote to).</summary>
    public static async Task<string> CartSignatureAsync(HttpClient shopper)
    {
        var cart = await shopper.GetFromJsonAsync<ThreeCommerce.Ordering.Api.Endpoints.CartResponse>("/cart");
        return ShippingCartSignature.Of(cart!.Items.Select(i => (i.ProductId, i.VariantId, i.Quantity)));
    }

    public async Task InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _rabbitMq.StartAsync());
        RabbitMqUri = _rabbitMq.GetConnectionString();
        await _postgres.ExecScriptAsync("CREATE DATABASE ordering_db;");
        await _postgres.ExecScriptAsync("CREATE DATABASE payments_db;");
        // Catalog is started LAZILY (see Catalog) — only the suites that compare checkout with the
        // storefront listing pay for it. Its migrations need citext + pg_trgm (product search).
        await _postgres.ExecScriptAsync("CREATE DATABASE catalog_db;");
        // Fulfillment (the recorded shipping quotes checkout charges, ADR-0071) is started lazily too.
        await _postgres.ExecScriptAsync("CREATE DATABASE fulfillment_db;");
        var ext = await _postgres.ExecAsync(["psql", "-U", "postgres", "-d", "catalog_db", "-c",
            "CREATE EXTENSION IF NOT EXISTS citext; CREATE EXTENSION IF NOT EXISTS pg_trgm;"]);
        if (ext.ExitCode != 0)
        {
            throw new InvalidOperationException($"Setup SQL failed on catalog_db: {ext.Stderr}");
        }

        // Identity (the PDP the refund endpoint asks) is started lazily too; its migrations need citext.
        await _postgres.ExecScriptAsync("CREATE DATABASE identity_db;");
        var identityExt = await _postgres.ExecAsync(["psql", "-U", "postgres", "-d", "identity_db", "-c", "CREATE EXTENSION IF NOT EXISTS citext;"]);
        if (identityExt.ExitCode != 0)
        {
            throw new InvalidOperationException($"Setup SQL failed on identity_db: {identityExt.Stderr}");
        }

        Ordering = CreateFactory<ThreeCommerce.Ordering.Api.IApiMarker, OrderingDbContext>("ordering_db");
        Payments = CreateFactory<ThreeCommerce.Payments.Api.IApiMarker, PaymentsDbContext>("payments_db");
        await SeedDefaultStorefrontAsync();
        _refundAdminUserId = await PdpTestSupport.SeedStaffUserAsync(Identity, "admin", platformAdmin: true);

        _publishBus = Bus.Factory.CreateUsingRabbitMq(cfg => cfg.Host(new Uri(RabbitMqUri)));
        await _publishBus.StartAsync();
    }

    /// <summary>
    /// The store a test's request is attributed to when it names none (ADR-0072): a REAL, live storefront of the default
    /// tenant (EUR, 0 %, exclusive, ships worldwide), seeded into Ordering's StorefrontTaxCopy projection at start-up.
    /// Its id is the tenant id the suites always used as their "default storefront" (quotes, ledger accounts), so only
    /// its copy is new: checkout no longer sells for a store it has no copy of. <see cref="GatewayStandIn"/> stamps it.
    /// </summary>
    public static readonly Guid DefaultStorefrontId = new("00000000-0000-0000-0000-000000000001");

    /// <summary>The default tenant every in-process request belongs to (the gateway's DefaultTenantId).</summary>
    public static readonly Guid DefaultTenantId = new("00000000-0000-0000-0000-000000000001");

    private async Task SeedDefaultStorefrontAsync()
    {
        using var scope = Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        if (await db.StorefrontTaxCopies.AnyAsync(c => c.StorefrontId == DefaultStorefrontId))
        {
            return;
        }

        db.StorefrontTaxCopies.Add(new StorefrontTaxCopy
        {
            StorefrontId = DefaultStorefrontId,
            TenantId = DefaultTenantId,
            Currency = "EUR",
            TaxRateBasisPoints = 0,
            TaxInclusive = false,
            IsLive = true,
        });
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Seeds a storefront into Ordering's StorefrontTaxCopy projection (stands in for Catalog's StorefrontConfigChanged)
    /// and returns its id — checkout only sells for a projected, live storefront of the request's tenant (ADR-0072).
    /// </summary>
    public async Task<Guid> SeedStorefrontAsync(
        string currency = "EUR", int taxRateBasisPoints = 0, bool taxInclusive = false, bool isLive = true, Guid? tenantId = null,
        int discountBasisPoints = 0, StorefrontVisibility visibility = StorefrontVisibility.Public, bool isPreview = false,
        string accessVersion = "")
    {
        var storefrontId = Guid.CreateVersion7();
        using var scope = Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        db.StorefrontTaxCopies.Add(new StorefrontTaxCopy
        {
            StorefrontId = storefrontId,
            TenantId = tenantId ?? DefaultTenantId,
            Currency = currency,
            TaxRateBasisPoints = taxRateBasisPoints,
            TaxInclusive = taxInclusive,
            IsLive = isLive,
            DiscountBasisPoints = discountBasisPoints,
            Visibility = visibility, // ADR-0083
            IsPreview = isPreview,
            AccessVersion = accessVersion,
        });
        await db.SaveChangesAsync();
        return storefrontId;
    }

    /// <summary>
    /// Stands in for the gateway's DomainResolutionMiddleware in front of the in-process Ordering host: a request with
    /// no <c>X-3C-Storefront-Id</c> gets <see cref="DefaultStorefrontId"/> — as a host mapped to a real store would in
    /// production. A test that sets the header (a real store, another tenant's, or the synthetic default) keeps it.
    /// </summary>
    private sealed class GatewayStandIn : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                if (!context.Request.Headers.ContainsKey("X-3C-Storefront-Id"))
                {
                    context.Request.Headers["X-3C-Storefront-Id"] = DefaultStorefrontId.ToString();
                }

                return nextMiddleware(context);
            });
            app.Use(CatalogPublicationStandInAsync);
            next(app);
        };
    }

    /// <summary>
    /// Products a test seeded straight into Ordering's copies (<see cref="SeedProductAsync"/>,
    /// <see cref="MarkSellableEverywhereAsync"/>) — standing in for products Catalog has Active and published on every
    /// storefront the suites shop on (ADR-0079). Products made through Catalog's API, or seeded without this, are not in
    /// it: their sellability comes from the real events, which is what the ADR-0079 suites exercise.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, byte> SellableEverywhere = new();

    /// <summary>
    /// Records <paramref name="productId"/> (already in Ordering's ProductCopies) as Active in Ordering's status copy and
    /// published on every storefront a test request names (<see cref="CatalogPublicationStandInAsync"/>) — the Catalog
    /// facts (ADR-0079) a directly-seeded product would have. Checkout refuses a product without them.
    /// </summary>
    public async Task MarkSellableEverywhereAsync(Guid productId, Guid? tenantId = null)
    {
        using var scope = Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        if (!await db.ProductStatusCopies.AnyAsync(s => s.ProductId == productId))
        {
            db.ProductStatusCopies.Add(new ProductStatusCopy
            {
                ProductId = productId,
                TenantId = tenantId ?? DefaultTenantId,
                Status = ProductSaleStatus.Active,
                AsOf = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero),
            });
            await db.SaveChangesAsync();
        }

        SellableEverywhere.TryAdd(productId, 0);
    }

    /// <summary>
    /// Stands in for Catalog publishing every <see cref="SellableEverywhere"/> product on the storefront a cart/checkout
    /// request names (the gateway header and the client's <c>storefrontId</c> hint, query or JSON body) — inserted only
    /// where Ordering holds no publication fact yet, so a test that unpublishes a product keeps its own state.
    /// </summary>
    private static async Task CatalogPublicationStandInAsync(HttpContext context, RequestDelegate next)
    {
        var path = context.Request.Path.Value ?? string.Empty;
        if (!SellableEverywhere.IsEmpty && (path.StartsWith("/checkout", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/cart", StringComparison.OrdinalIgnoreCase)))
        {
            var stores = new HashSet<Guid>();
            if (Guid.TryParse(context.Request.Headers["X-3C-Storefront-Id"].FirstOrDefault(), out var header))
            {
                stores.Add(header);
            }

            if (Guid.TryParse(context.Request.Query["storefrontId"].FirstOrDefault(), out var query))
            {
                stores.Add(query);
            }

            if (HttpMethods.IsPost(context.Request.Method)
                && (context.Request.ContentType ?? string.Empty).Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                context.Request.EnableBuffering();
                try
                {
                    using var body = await System.Text.Json.JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
                    if (body.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object)
                    {
                        foreach (var property in body.RootElement.EnumerateObject())
                        {
                            if (string.Equals(property.Name, "storefrontId", StringComparison.OrdinalIgnoreCase)
                                && property.Value.ValueKind == System.Text.Json.JsonValueKind.String
                                && Guid.TryParse(property.Value.GetString(), out var hint))
                            {
                                stores.Add(hint);
                            }
                        }
                    }
                }
                catch (System.Text.Json.JsonException)
                {
                    // Not JSON after all — the endpoint answers it (a 400 problem).
                }
                finally
                {
                    context.Request.Body.Position = 0;
                }
            }

            if (stores.Count > 0)
            {
                var db = context.RequestServices.GetRequiredService<OrderingDbContext>();
                var products = SellableEverywhere.Keys.ToArray();
                foreach (var store in stores)
                {
                    await db.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO ordering."ProductPublicationCopies" ("ProductId", "StorefrontId", "TenantId", "Published", "AsOf")
                        SELECT p, {store}, {DefaultTenantId}, TRUE, TIMESTAMPTZ '2000-01-01T00:00:00Z' FROM unnest({products}) AS p
                        ON CONFLICT DO NOTHING
                        """, context.RequestAborted);
                }
            }
        }

        await next(context);
    }

    /// <summary>Publishes straight to the broker (no outbox), standing in for another service.</summary>
    public Task PublishAsync<T>(T message) where T : class => _publishBus!.Publish(message);

    /// <summary>
    /// Publishes like <see cref="PublishAsync{T}"/> with a fresh message id, and waits until each host's consumer has
    /// FINISHED with it: its inbox row (keyed by the message id, written in the consumer's own outbox transaction) is
    /// marked Consumed. That tells a message that was applied OR deliberately dropped (ADR-0100) from one still in flight —
    /// which no read-model poll can. Pass every service that consumes <typeparamref name="T"/> the test asserts on.
    /// </summary>
    public async Task PublishAndAwaitConsumedAsync<T>(T message, params (IServiceProvider Services, Type DbContext)[] consumers)
        where T : class
    {
        var messageId = NewId.NextGuid();
        await _publishBus!.Publish(message, context => context.MessageId = messageId);
        foreach (var (services, dbContextType) in consumers)
        {
            await Eventually.UntilAsync(
                async () =>
                {
                    using var scope = services.CreateScope();
                    var db = (DbContext)scope.ServiceProvider.GetRequiredService(dbContextType);
                    return await db.Set<MassTransit.EntityFrameworkCoreIntegration.InboxState>().AsNoTracking().AnyAsync(i => i.MessageId == messageId && i.Consumed != null);
                },
                () => new TimeoutException($"{typeof(T).Name} {messageId} was not consumed by {dbContextType.Name}'s service (faulted or never delivered)."),
                TimeSpan.FromSeconds(30));
        }
    }

    /// <summary>
    /// Subscribes the test to every <typeparamref name="T"/> published from now on (a temporary, auto-deleted queue bound
    /// to the message's exchange), so a test can assert an event a service published. Stop it (<c>StopAsync</c>) when done.
    /// </summary>
    public async Task<(System.Collections.Concurrent.ConcurrentQueue<T> Seen, HostReceiveEndpointHandle Handle)> ObserveAsync<T>()
        where T : class
    {
        var seen = new System.Collections.Concurrent.ConcurrentQueue<T>();
        var handle = _publishBus!.ConnectReceiveEndpoint($"test-observe-{typeof(T).Name}-{Guid.NewGuid():N}", endpoint =>
        {
            if (endpoint is IRabbitMqReceiveEndpointConfigurator rabbit)
            {
                rabbit.AutoDelete = true;
                rabbit.Durable = false;
            }

            endpoint.Handler<T>(context =>
            {
                seen.Enqueue(context.Message);
                return Task.CompletedTask;
            });
        });
        await handle.Ready;
        return (seen, handle);
    }

    /// <summary>
    /// Approval-gated availability (DECISION A): publishes <see cref="SupplierApprovalChanged"/> (as the
    /// Entity service would) and waits for Ordering's SupplierApprovalCopy projection. Checkout only counts
    /// an offer whose supplier is approved, so any seeded offer must have its supplier approved to be
    /// buyable; pass <paramref name="approved"/> false to leave (or revoke) it unapproved.
    /// </summary>
    public async Task ApproveSupplierAsync(Guid supplierId, bool approved = true)
    {
        var tenantId = new Guid("00000000-0000-0000-0000-000000000001");
        await PublishAsync(new SupplierApprovalChanged(tenantId, supplierId, approved));

        await Eventually.UntilAsync(
            async () =>
            {
                using var scope = Ordering.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
                return await db.SupplierApprovalCopies.AnyAsync(s => s.SupplierId == supplierId && s.Approved == approved);
            },
            () => new TimeoutException($"SupplierApprovalCopy for supplier {supplierId} did not project (approved={approved})."),
            TimeSpan.FromSeconds(20));
    }

    /// <summary>
    /// Chaos hook (NFR-2): tears down and re-creates the Ordering host — the saga's owner —
    /// to simulate an outage. Its durable queues survive on the broker, so messages published
    /// while it is down are delivered on restart. Safe because the collection runs serially.
    /// </summary>
    public async Task RestartOrderingAsync()
    {
        await Ordering.DisposeAsync();
        Ordering = CreateFactory<ThreeCommerce.Ordering.Api.IApiMarker, OrderingDbContext>("ordering_db");
        // Force the host to build so its bus/consumers reconnect before we poll it.
        _ = Ordering.Services;
    }

    /// <summary>
    /// Seeds a guest order (no user) with a given email; returns its id. <paramref name="createdAt"/>
    /// lets a test place the order in the past (e.g. a year before the account is created) to prove the
    /// attach sweep is time-agnostic.
    /// </summary>
    public async Task<Guid> SeedGuestOrderAsync(string email, DateTimeOffset? createdAt = null)
    {
        var id = Guid.CreateVersion7();
        using var scope = Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        db.Orders.Add(new Order
        {
            Id = id,
            UserId = null,
            Email = email,
            Status = OrderStatus.Confirmed,
            NetMinor = 1000,
            TaxMinor = 190,
            GrossMinor = 1190,
            Currency = "EUR",
            ShipName = "Guest",
            ShipLine1 = "1 St",
            ShipCity = "Berlin",
            ShipPostcode = "10115",
            ShipCountry = "DE",
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return id;
    }

    public async Task<Guid?> OrderUserIdAsync(Guid orderId)
    {
        using var scope = Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        return (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderId)).UserId;
    }

    /// <summary>Whether the Order row has materialized (the saga's owner creates it on confirmation).</summary>
    public async Task<bool> OrderExistsAsync(Guid orderId)
    {
        using var scope = Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        return await db.Orders.AsNoTracking().AnyAsync(o => o.Id == orderId);
    }

    /// <summary>The user recorded for a verified email in Ordering's read copy (FR-7), if any.</summary>
    public async Task<Guid?> VerifiedCustomerUserIdAsync(string email)
    {
        using var scope = Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        var copy = await db.VerifiedCustomerCopies.AsNoTracking()
            .SingleOrDefaultAsync(c => c.Email == email.ToLowerInvariant());
        return copy?.UserId;
    }

    public async Task DisposeAsync()
    {
        string? leaked;
        try
        {
            if (_publishBus is not null)
            {
                await _publishBus.StopAsync();
            }

            await Ordering.DisposeAsync();
            await Payments.DisposeAsync();
            if (_identity is not null)
            {
                await _identity.DisposeAsync();
            }

            if (_catalog is not null)
            {
                await _catalog.DisposeAsync();
            }

            if (_fulfillment is not null)
            {
                await _fulfillment.DisposeAsync();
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

    /// <summary>Seeds a product into Ordering's local read copy (stands in for a Catalog event).</summary>
    public async Task<Guid> SeedProductAsync(long priceMinor, string currency = "EUR")
    {
        var id = Guid.CreateVersion7();
        using var scope = Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        db.ProductCopies.Add(new ProductCopy
        {
            ProductId = id,
            Slug = $"p-{id:N}",
            Title = "Test Product",
            MinPriceMinor = priceMinor,
            Currency = currency,
            ImageUrl = null,
        });
        await db.SaveChangesAsync();
        await MarkSellableEverywhereAsync(id);
        return id;
    }

    /// <summary>
    /// Seeds a product whose lines will resolve to a supplier + per-unit supplier cost, so a confirmed
    /// order raises OrderCostsRecognized (COGS accrual). Drives the REAL production wiring: the product
    /// read copy is seeded (cart/checkout price against it, and its own SupplierCostMinor is left 0 —
    /// dormant legacy), while the supplier + cost arrive via a published <see cref="OfferChanged"/> that
    /// Ordering's OfferChangedConsumer projects into an OfferCopy — no direct EF write to OfferCopy.
    /// <paramref name="offerCurrency"/> defaults to the order currency; pass a different value to prove an
    /// offer in another currency never supplies (nor costs) the line (ADR-0059 supply rule).
    /// </summary>
    public async Task<(Guid ProductId, Guid SupplierId)> SeedSuppliedProductAsync(
        long priceMinor, long supplierCostMinor, string currency = "EUR", string? offerCurrency = null,
        FulfilmentType fulfilmentType = FulfilmentType.Dropship, bool approved = true)
    {
        var productId = await SeedProductAsync(priceMinor, currency);
        var supplierId = Guid.CreateVersion7();
        var tenantId = new Guid("00000000-0000-0000-0000-000000000001");
        var costCurrency = offerCurrency ?? currency;

        // DECISION A: approve the supplier by default so its offer counts at checkout; a caller wanting to
        // prove the block passes approved:false (the offer projects but the line has no valid supply).
        if (approved)
        {
            await ApproveSupplierAsync(supplierId);
        }

        await PublishAsync(new OfferChanged(
            OfferId: Guid.CreateVersion7(),
            TenantId: tenantId,
            ProductId: productId,
            VariantId: null,
            SupplierId: supplierId,
            SupplyCategory: fulfilmentType.RequiresShipping() ? SupplyCategory.Physical : SupplyCategory.Digital,
            FulfilmentType: fulfilmentType,
            PricingModel: PricingModel.OneTime,
            BillingPeriod: BillingPeriod.Once,
            Priority: 0,
            Active: true,
            SupplierCostMinor: supplierCostMinor,
            Currency: costCurrency));

        // Wait for the projection so checkout resolves the supplier and the accrual can read the cost.
        await Eventually.UntilAsync(
            async () =>
            {
                using var scope = Ordering.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
                return await db.OfferCopies.AnyAsync(o => o.ProductId == productId && o.SupplierCostMinor == supplierCostMinor);
            },
            () => new TimeoutException($"OfferCopy for product {productId} did not project."),
            TimeSpan.FromSeconds(20));
        return (productId, supplierId);
    }

    /// <summary>
    /// Publishes (or re-publishes, with the same <paramref name="offerId"/>) one offer for an existing product,
    /// as Catalog would, and waits for Ordering's OfferCopy to carry exactly this version (cost, priority,
    /// scope, currency, offer price). The supplier's approval is left to the caller (<see cref="ApproveSupplierAsync"/>).
    /// </summary>
    public async Task<Guid> PublishOfferAsync(
        Guid productId, Guid supplierId, string currency, long supplierCostMinor, int priority,
        Guid? storefrontId = null, FulfilmentType fulfilmentType = FulfilmentType.Dropship,
        PricingModel pricingModel = PricingModel.OneTime, BillingPeriod billingPeriod = BillingPeriod.Once,
        Guid? offerId = null, bool active = true, long priceMinor = 0)
    {
        var id = offerId ?? Guid.CreateVersion7();
        await PublishAsync(new OfferChanged(
            OfferId: id,
            TenantId: new Guid("00000000-0000-0000-0000-000000000001"),
            ProductId: productId,
            VariantId: null,
            SupplierId: supplierId,
            SupplyCategory: fulfilmentType.RequiresShipping() ? SupplyCategory.Physical : SupplyCategory.Digital,
            FulfilmentType: fulfilmentType,
            PricingModel: pricingModel,
            BillingPeriod: billingPeriod,
            Priority: priority,
            Active: active,
            SupplierCostMinor: supplierCostMinor,
            Currency: currency,
            PriceMinor: priceMinor,
            StorefrontId: storefrontId));

        await Eventually.UntilAsync(
            async () =>
            {
                using var scope = Ordering.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
                return await db.OfferCopies.AnyAsync(o => o.OfferId == id && o.SupplierCostMinor == supplierCostMinor
                        && o.Priority == priority && o.Active == active && o.StorefrontId == storefrontId && o.Currency == currency
                        && o.PriceMinor == priceMinor);
            },
            () => new TimeoutException($"OfferCopy {id} for product {productId} did not project."),
            TimeSpan.FromSeconds(20));
        return id;
    }

    /// <summary>
    /// Puts <paramref name="onHand"/> units of a product in a fresh warehouse location of the checkout tenant (Fulfillment
    /// is the single stock owner). Since ADR-0078 checkout holds a Warehouse line's stock before charging, so a test that
    /// checks out a Warehouse offer must stock it first (else 409 OutOfStock). Starts the Fulfillment host.
    /// </summary>
    public async Task<Guid> SeedWarehouseStockAsync(Guid productId, int onHand, Guid? variantId = null)
    {
        using var scope = Fulfillment.Services.CreateScope();
        var inventory = scope.ServiceProvider.GetRequiredService<ThreeCommerce.Fulfillment.Infrastructure.InventoryService>();
        var tenantId = new Guid("00000000-0000-0000-0000-000000000001");
        var location = await inventory.CreateLocationAsync(
            tenantId, Guid.CreateVersion7(), null, "Test DC", ThreeCommerce.Fulfillment.Domain.LocationKind.TenantWarehouse, default);
        await inventory.SetStockAsync(tenantId, location.Id, productId, variantId, onHand, default);
        return location.Id;
    }

    public async Task<long> TrialBalanceAsync()
    {
        using var scope = Payments.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var debits = await db.JournalLines.SumAsync(l => l.DebitMinor);
        var credits = await db.JournalLines.SumAsync(l => l.CreditMinor);
        return debits - credits;
    }

    /// <summary>
    /// A SECOND Ordering host on the same database and broker — another replica — with <paramref name="configureServices"/>
    /// applied after the app's own registrations (e.g. a stand-in request client). Its bus shares the queues with
    /// <see cref="Ordering"/>, exactly like a scaled-out deployment. The test owns it: dispose it (<c>await using</c>).
    /// </summary>
    public WebApplicationFactory<ThreeCommerce.Ordering.Api.IApiMarker> CreateOrderingReplica(Action<IServiceCollection> configureServices) =>
        CreateFactory<ThreeCommerce.Ordering.Api.IApiMarker, OrderingDbContext>("ordering_db", configureServices);

    private WebApplicationFactory<TMarker> CreateFactory<TMarker, TDbContext>(string database, Action<IServiceCollection>? configureServices = null)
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
            builder.UseSetting("Stripe:SecretKey", string.Empty); // force the fake provider
            builder.UseSetting("Scheduling:Enabled", "false");
            // ADR-0071: an unlisted currency has NO flat shipping fallback in production (checkout needs a quoted rate).
            // The suites here sell in fictional currencies (QBA, SGD…) to isolate their stores, so this host opts into
            // the deployment-wide default for them; QXF stays off so the fail-closed refusal is still pinned over HTTP.
            builder.UseSetting("Shipping:FlatFallback:Default", "4.99");
            builder.UseSetting("Shipping:FlatFallback:QXF", "off");
            // Identity: no dev admin seeding (tests seed their own staff users).
            builder.UseSetting("Identity:SeedAdmin:Email", string.Empty);
            // Host start waits for the bus, so a disposed factory can't leave a zombie consumer on the
            // shared broker (TestBusHosting).
            builder.ConfigureServices(services => services.AddTestBusHosting(tracked));
            if (typeof(TMarker) == typeof(ThreeCommerce.Ordering.Api.IApiMarker))
            {
                builder.ConfigureServices(services => services.AddTransient<IStartupFilter, GatewayStandIn>());
            }

            // Refund endpoints ask the PDP — the in-process Identity host (refund_permission_enforcement).
            PdpTestSupport.RoutePdpTo(builder, () => Identity);
            if (configureServices is not null)
            {
                builder.ConfigureServices(configureServices);
            }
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
}
