using MassTransit;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Metrics;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Configuration;
using ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;
using ThreeCommerce.BuildingBlocks.Infrastructure.Observability;
using ThreeCommerce.BuildingBlocks.Infrastructure.Scheduling;
using ThreeCommerce.BuildingBlocks.Infrastructure.Web;
using ThreeCommerce.BuildingBlocks.Observability.WebSecurity;
using ThreeCommerce.Ordering.Api;
using ThreeCommerce.Ordering.Api.Endpoints;
using ThreeCommerce.Ordering.Infrastructure;
using ThreeCommerce.Ordering.Infrastructure.Consumers;
using ThreeCommerce.Ordering.Infrastructure.Projections;
using ThreeCommerce.Ordering.Infrastructure.Sagas;
using ThreeCommerce.Ordering.Infrastructure.Scheduling;

var builder = WebApplication.CreateBuilder(args);
builder.AddContainerConfig();

builder.AddServiceTelemetry("ordering");
builder.Services.AddApiProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddValidation();
builder.Services.AddDbContext<OrderingDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Database"), o => o.MigrationsHistoryTable("__EFMigrationsHistory", "public")));

builder.Services.AddServiceBus<OrderingDbContext>(builder.Configuration,
    bus =>
    {
        bus.AddConsumer<PingRequestedConsumer>();
        bus.AddConsumer<ProductCopyConsumer>();
        bus.AddConsumer<ProductStatusChangedConsumer>(); // product sellability (ADR-0079)
        bus.AddConsumer<ProductPublicationChangedConsumer>();
        bus.AddConsumer<StorefrontConfigConsumer>();
        bus.AddConsumer<OfferChangedConsumer>();
        bus.AddConsumer<PromotionChangedConsumer>();
        bus.AddConsumer<SupplierApprovalChangedConsumer>(); // approval-gated availability (DECISION A)
        bus.AddConsumer<SupplierWarehouseChangedConsumer>(); // warehouse address read model (Collect at warehouse)
        bus.AddConsumer<ProductTypeShippingPolicyChangedConsumer>();
        // Partitioned by order id: an order's status events — and the guest-owner attach the EmailVerified
        // sweep fans out — apply one at a time, in order (see PartitionByOrder).
        bus.AddConsumer<OrderStatusConsumer>()
            .Endpoint(e => e.AddConfigureEndpointCallback(OrderStatusConsumer.PartitionByOrder));
        bus.AddConsumer<GuestOrderAttachConsumer>();
        bus.AddConsumer<RmaDispositionSetConsumer>(); // values RMA returned goods → ReturnedGoodsValued (phase 1)
        bus.AddConsumer<EuDistanceRenewalConsumer>(); // a cross-border renewal counts toward the OSS threshold (ADR-0063 § 16)
        bus.AddSagaStateMachine<CheckoutStateMachine, CheckoutState>()
            .EntityFrameworkRepository(r =>
            {
                r.ExistingDbContext<OrderingDbContext>();
                r.UsePostgres();
                r.LockStatementProvider = new MassTransit.EntityFrameworkCoreIntegration.PostgresLockStatementProvider(enableSchemaCaching: false);
            });
        bus.AddRequestClient<AuthorizePayment>();
        bus.AddRequestClient<ThreeCommerce.BuildingBlocks.Contracts.Fulfillment.ResolveShippingQuote>(); // the charged shipping quote (ADR-0071)
        bus.AddRequestClient<ThreeCommerce.BuildingBlocks.Contracts.Fulfillment.ReserveStock>(); // warehouse stock held before charging (ADR-0078)
        bus.AddRequestClient<ThreeCommerce.BuildingBlocks.Contracts.Fulfillment.QuoteShipping>(); // server-built shipping quotes (ADR-0080)
    });
// No message scheduler: the checkout timeout is a deadline on the saga row, fired by the checkout-expiry
// sweep below (ADR-0073) — an in-memory scheduled message was lost on every restart or redeploy.

builder.Services.AddServiceHealth<OrderingDbContext>();
builder.Services.AddInternalClaimsAuth(builder.Configuration, builder.Environment);
builder.Services.AddAuditRecorder("ordering");
builder.Services.AddSingleton(TimeProvider.System);
// Storefront visibility (ADR-0083): the access-token key shared with Catalog — checkout admits a password / preview-only
// store only with its token.
var storefrontAccessKey = new ThreeCommerce.Ordering.Api.Endpoints.StorefrontAccessKey(
    ThreeCommerce.BuildingBlocks.Infrastructure.StorefrontAccess.StorefrontAccessToken.ResolveKey(builder.Configuration, builder.Environment));
builder.Services.AddSingleton(storefrontAccessKey);
builder.Services.AddScoped<CartService>();
// Coupon redemption lifecycle (ADR-0052): reserve at checkout, confirm/release on the saga's terminal
// transitions. Scoped so it shares the request/consumer DbContext (and therefore its transaction).
builder.Services.AddScoped<PromotionRedemptionService>();
// Per-storefront order numbers, allocated atomically outside the confirming consumer's transaction (gaps allowed).
builder.Services.AddScoped<OrderNumberAllocator>();

// The durable checkout timeout (ADR-0073): every minute, cancel each checkout whose payment window ran out
// (replica-safe via an advisory lock), recorded as a JobRun. Gated by Scheduling:Enabled (default on) like the
// other services' jobs — integration tests boot many hosts in one process and call the sweeper directly.
builder.Services.AddScoped<CheckoutExpirySweeper>();
builder.Services.AddScoped<IJobRunStore, EfJobRunStore<OrderingDbContext>>();
builder.Services.AddScoped<IScheduleOverrideStore, EfScheduleOverrideStore<OrderingDbContext>>();
if (builder.Configuration.GetValue("Scheduling:Enabled", true))
{
    builder.Services.AddScheduledJobs(builder.Configuration, "ordering", jobs => jobs
        .Add<CheckoutExpiryJob>(CheckoutExpiryJob.JobName, CheckoutExpiryJob.Cron));
}

// ordering_checkout_expiry_swept_total / _stuck_sagas / _orphan_attempts (the stuck-checkout alerts, audit C3).
builder.Services.ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddMeter(CheckoutExpiryMetrics.MeterName));

ThreeCommerce.Ordering.Api.Endpoints.CartEndpoints.StoreCurrency = builder.Configuration["Store:Currency"] ?? "EUR";

// The cookie this service sets reaches the browser through the gateway: Secure outside Development (ADR-0082).
builder.Services.AddCookieSecurity(builder.Configuration, builder.Environment);

var app = builder.Build();

if (storefrontAccessKey.Key is null)
{
    app.Logger.LogWarning(
        "Storefront access tokens are off: set StorefrontAccess:SigningKey (shared with Catalog) — password stores and preview links can't check out (ADR-0083)");
}

app.UseApiProblemDetails();
app.UseCookieSecurity();
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseAuthentication();
app.UseAuthorization();
app.MapServiceHealth();
if (app.Configuration.GetValue("Scheduling:Enabled", true))
{
    app.MapJobControl(); // JobControlService is only registered when the scheduler is enabled
}

app.MapCart();
app.MapCartShipping();
app.MapCheckout();
app.MapOrders();

app.Run();

public partial class Program;
