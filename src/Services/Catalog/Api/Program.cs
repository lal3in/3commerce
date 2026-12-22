using Microsoft.EntityFrameworkCore;
using Npgsql;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Configuration;
using ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;
using ThreeCommerce.BuildingBlocks.Infrastructure.Observability;
using ThreeCommerce.BuildingBlocks.Infrastructure.Storage;
using ThreeCommerce.BuildingBlocks.Infrastructure.Web;
using ThreeCommerce.Catalog.Api.Endpoints;
using ThreeCommerce.Catalog.Domain;
using ThreeCommerce.Catalog.Infrastructure;
using ThreeCommerce.Catalog.Infrastructure.Importers;
using ThreeCommerce.Catalog.Infrastructure.Search;

var builder = WebApplication.CreateBuilder(args);
builder.AddContainerConfig();

builder.AddServiceTelemetry("catalog");
builder.Services.AddApiProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddValidation();
// Dynamic JSON lets Npgsql serialize Dictionary/List POCO properties to jsonb.
var catalogDataSource = new NpgsqlDataSourceBuilder(builder.Configuration.GetConnectionString("Database"));
catalogDataSource.EnableDynamicJson();
builder.Services.AddSingleton(catalogDataSource.Build());
builder.Services.AddDbContext<CatalogDbContext>((sp, options) =>
    options.UseNpgsql(sp.GetRequiredService<NpgsqlDataSource>(), o => o.MigrationsHistoryTable("__EFMigrationsHistory", "public")));
builder.Services.AddServiceBus<CatalogDbContext>(builder.Configuration, bus =>
{
    bus.AddConsumer<ThreeCommerce.Catalog.Infrastructure.Consumers.InventoryAvailabilityConsumer>();
    // Go-live gate (ADR-0042). One message at a time per readiness endpoint: the consumer transaction is
    // REPEATABLE READ, so two events for the same storefront and signal (e.g. a carrier configured then
    // activated) consumed in parallel fail with 40001, and the retried one can land last with a stale value.
    // Serial consumption keeps queue order. The two signals live in separate tables, so they still run in parallel.
    bus.AddConsumer<ThreeCommerce.Catalog.Infrastructure.Consumers.StorefrontCarrierReadinessConsumer>()
        .Endpoint(e => e.ConcurrentMessageLimit = 1);
    bus.AddConsumer<ThreeCommerce.Catalog.Infrastructure.Consumers.StorefrontPaymentReadinessConsumer>()
        .Endpoint(e => e.ConcurrentMessageLimit = 1);
    bus.AddConsumer<ThreeCommerce.Catalog.Infrastructure.Consumers.CurrencyProjectionConsumer>(); // currency registry projection (currency_2)
    bus.AddConsumer<ThreeCommerce.Catalog.Infrastructure.Consumers.RepublishProductFactsConsumer>(); // ADR-0079 backfill batches
    bus.AddConsumer<ThreeCommerce.Catalog.Infrastructure.Consumers.SupplierApprovalConsumer>(); // approval-gated availability (DECISION A)
});
builder.Services.AddServiceHealth<CatalogDbContext>();
builder.Services.AddInternalClaimsAuth(builder.Configuration, builder.Environment);
builder.Services.AddAuditRecorder("catalog");

builder.Services.AddScoped<ISupplierImporter, SampleDataImporter>();
builder.Services.AddScoped<ISearchProvider, PostgresSearchProvider>();
builder.Services.AddScoped<ProductTypeShippingPolicyService>();
builder.Services.AddScoped<ProductFactsRepublisher>();
builder.Services.AddSingleton(TimeProvider.System);
// Storefront visibility (ADR-0083): access passwords (Argon2id) + the access-token key shared with Ordering.
builder.Services.AddSingleton<ThreeCommerce.Catalog.Infrastructure.Security.StorefrontPasswordHasher>();
var storefrontAccess = StorefrontAccessSettings.From(builder.Configuration, builder.Environment);
builder.Services.AddSingleton(storefrontAccess);
builder.Services.AddSingleton<IObjectStore>(_ => new LocalFileObjectStore(
    builder.Configuration["Storage:RootPath"] ?? Path.Combine(builder.Environment.ContentRootPath, "object-store")));

var app = builder.Build();

if (storefrontAccess.Key is null)
{
    // Not fatal, and safe: no access token is minted or accepted, so password-protected and preview-only stores stay
    // closed. Logged so a deployment without the key is visible.
    app.Logger.LogWarning(
        "Storefront access tokens are off: set StorefrontAccess:SigningKey (shared with Ordering) — password stores and preview links won't open (ADR-0083)");
}

app.UseApiProblemDetails();
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}
app.UseAuthentication();
app.UseAuthorization();
app.MapServiceHealth();
// The Phase-1 messaging-spine demo writes a row and publishes per anonymous call (audit F-I, ADR-0099): Development
// (and tests, which run as Development) only — or an explicit Ping:Enabled opt-in. Production answers 404.
if (app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("Ping:Enabled"))
{
    app.MapPing();
}
app.MapProducts();
app.MapReviews();
app.MapAdmin();
app.MapStorefrontAdmin();
app.MapProductTypes();
app.MapOffers();
app.MapPromotions();
app.MapCatalogImages();

app.Run();

public partial class Program;
