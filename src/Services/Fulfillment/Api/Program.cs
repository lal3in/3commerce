using MassTransit;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Metrics;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Authz;
using ThreeCommerce.BuildingBlocks.Infrastructure.Configuration;
using ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;
using ThreeCommerce.BuildingBlocks.Infrastructure.Observability;
using ThreeCommerce.BuildingBlocks.Infrastructure.Scheduling;
using ThreeCommerce.BuildingBlocks.Infrastructure.Web;
using ThreeCommerce.Fulfillment.Api.Endpoints;
using ThreeCommerce.Fulfillment.Domain.Carriers;
using ThreeCommerce.Fulfillment.Infrastructure;
using ThreeCommerce.Fulfillment.Infrastructure.Carriers;
using ThreeCommerce.Fulfillment.Infrastructure.Consumers;
using ThreeCommerce.Fulfillment.Infrastructure.Scheduling;

var builder = WebApplication.CreateBuilder(args);
builder.AddContainerConfig();

builder.AddServiceTelemetry("fulfillment");
builder.Services.AddApiProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddValidation();
builder.Services.AddDbContext<FulfillmentDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Database"), o => o.MigrationsHistoryTable("__EFMigrationsHistory", "public")));
builder.Services.AddServiceBus<FulfillmentDbContext>(builder.Configuration, bus =>
{
    // queue fulfillment-order-confirmed — Notifications owns order-confirmed (ADR-0060). Partitioned by order id:
    // messages for one order are fulfilled one at a time (see PartitionByOrder).
    bus.AddConsumer<FulfillmentOrderConfirmedConsumer>()
        .Endpoint(e => e.AddConfigureEndpointCallback(FulfillmentOrderConfirmedConsumer.PartitionByOrder));
    bus.AddConsumer<OrderDeliveredConsumer>();
    bus.AddConsumer<RestockRequestedConsumer>();
    bus.AddConsumer<FulfillmentStorefrontDuplicatedConsumer>(); // queue fulfillment-storefront-duplicated — Payments owns storefront-duplicated (ADR-0060)
    bus.AddConsumer<ShippingQuoteResolutionConsumer>(); // checkout resolves the persisted quote it charges (ADR-0071)
    bus.AddConsumer<CartShippingQuoteConsumer>(); // Ordering quotes a cart from server-built parcels (ADR-0080)
    // Checkout holds warehouse stock before charging (ADR-0078): queue stock-reservation, one tenant at a time in-process.
    bus.AddConsumer<StockReservationConsumer>()
        .Endpoint(e => e.AddConfigureEndpointCallback(StockReservationConsumer.PartitionByTenant));
    // ... and gives it back on OrderCancelled / ReleaseStock (queue stock-reservation-release).
    bus.AddConsumer<StockReservationReleaseConsumer>();
});
builder.Services.AddServiceHealth<FulfillmentDbContext>();
builder.Services.AddAuditRecorder("fulfillment"); // admin mutations audit through the bus outbox (audit E5, ADR-0098)
builder.Services.AddPermissionGate(builder.Configuration); // the availability resync is a PEP (audit E8)
builder.Services.AddInternalClaimsAuth(builder.Configuration, builder.Environment);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<AvailabilityNotifier>();
builder.Services.AddScoped<InventoryService>();
builder.Services.AddScoped<ReservationService>();
builder.Services.AddScoped<CarrierService>();
builder.Services.AddScoped<ShipmentService>();
builder.Services.AddScoped<FulfilmentProcessor>();
builder.Services.AddScoped<OrderHoldService>();

// Carrier adapters (mt4_4): Fake is keyless and serves all three seams; AusPost/DHL are rate
// adapters (sandbox placeholders until credentials onboard). They self-register by CarrierCode.
builder.Services.AddSingleton<FakeCarrierProvider>();
builder.Services.AddSingleton<ICarrierRateProvider>(sp => sp.GetRequiredService<FakeCarrierProvider>());
builder.Services.AddSingleton<ICarrierLabelProvider>(sp => sp.GetRequiredService<FakeCarrierProvider>());
builder.Services.AddSingleton<ICarrierTrackingProvider>(sp => sp.GetRequiredService<FakeCarrierProvider>());
builder.Services.AddSingleton<ICarrierRateProvider, AustraliaPostRateProvider>();
builder.Services.AddSingleton<ICarrierRateProvider, DhlRateProvider>();
builder.Services.AddSingleton<ICarrierRateProvider, FedExRateProvider>();
builder.Services.AddSingleton<ICarrierRateProvider, UpsRateProvider>();
builder.Services.AddSingleton<ICarrierRateProvider, StarTrackRateProvider>();
builder.Services.AddSingleton<ICarrierRateProvider, PackAndSendRateProvider>();
builder.Services.AddSingleton<CarrierRegistry>();
builder.Services.AddSingleton<ParcelResolver>();
builder.Services.AddScoped<ShippingQuoteService>();
builder.Services.AddScoped<ShippingQuoteStore>();

// Dropship (mt4_4b): Fake supplier-order provider until real suppliers onboard (per-source creds).
builder.Services.AddSingleton<ThreeCommerce.Fulfillment.Domain.Dropship.ISupplierOrderProvider,
    ThreeCommerce.Fulfillment.Infrastructure.Dropship.FakeSupplierOrderProvider>();
builder.Services.AddScoped<ThreeCommerce.Fulfillment.Infrastructure.Dropship.SupplierOrderService>();
builder.Services.AddScoped<ThreeCommerce.Fulfillment.Infrastructure.Dropship.SupplierAvailabilityService>();

// Lapsed checkout stock holds are given back every minute (ADR-0078), replica-safe via an advisory lock, recorded as a
// JobRun. Gated by Scheduling:Enabled (default on) like the other services' jobs — the integration tests boot many hosts
// in one process and call the sweeper directly.
builder.Services.AddScoped<StockReservationExpirySweeper>();
builder.Services.AddScoped<IJobRunStore, EfJobRunStore<FulfillmentDbContext>>();
builder.Services.AddScoped<IScheduleOverrideStore, EfScheduleOverrideStore<FulfillmentDbContext>>();
if (builder.Configuration.GetValue("Scheduling:Enabled", true))
{
    builder.Services.AddScheduledJobs(builder.Configuration, "fulfillment", jobs => jobs
        .Add<StockReservationExpiryJob>(StockReservationExpiryJob.JobName, StockReservationExpiryJob.Cron));
}

// fulfillment_stock_reservations_total / _ended_total / fulfillment_stock_shortfall_total (stock alerts, audit C3).
builder.Services.ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddMeter(StockReservationMetrics.MeterName));

var app = builder.Build();

app.UseApiProblemDetails();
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

app.MapAdminShipments();
app.MapInventory();
app.MapCarriers();
app.MapShipping();
app.MapDropship();
app.MapOrderHolds();

app.Run();

public partial class Program;
