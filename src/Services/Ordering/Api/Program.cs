using MassTransit;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Configuration;
using ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;
using ThreeCommerce.BuildingBlocks.Infrastructure.Observability;
using ThreeCommerce.BuildingBlocks.Infrastructure.Web;
using ThreeCommerce.Ordering.Api;
using ThreeCommerce.Ordering.Api.Endpoints;
using ThreeCommerce.Ordering.Infrastructure;
using ThreeCommerce.Ordering.Infrastructure.Consumers;
using ThreeCommerce.Ordering.Infrastructure.Projections;
using ThreeCommerce.Ordering.Infrastructure.Sagas;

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
    },
    // In-memory scheduler backs the saga's 30-min checkout timeout (no broker plugin needed).
    configureTransport: (_, cfg) => cfg.UseInMemoryScheduler());

builder.Services.AddServiceHealth<OrderingDbContext>();
builder.Services.AddInternalClaimsAuth(builder.Configuration, builder.Environment);
builder.Services.AddAuditRecorder("ordering");
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<CartService>();
// Coupon redemption lifecycle (ADR-0052): reserve at checkout, confirm/release on the saga's terminal
// transitions. Scoped so it shares the request/consumer DbContext (and therefore its transaction).
builder.Services.AddScoped<PromotionRedemptionService>();
// Per-storefront order numbers, allocated atomically outside the confirming consumer's transaction (gaps allowed).
builder.Services.AddScoped<OrderNumberAllocator>();

ThreeCommerce.Ordering.Api.Endpoints.CartEndpoints.StoreCurrency = builder.Configuration["Store:Currency"] ?? "EUR";

var app = builder.Build();

app.UseApiProblemDetails();
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseAuthentication();
app.UseAuthorization();
app.MapServiceHealth();
app.MapCart();
app.MapCheckout();
app.MapOrders();

app.Run();

public partial class Program;
