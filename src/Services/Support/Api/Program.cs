using MassTransit;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Authz;
using ThreeCommerce.BuildingBlocks.Infrastructure.Configuration;
using ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;
using ThreeCommerce.BuildingBlocks.Infrastructure.Observability;
using ThreeCommerce.BuildingBlocks.Infrastructure.Web;
using ThreeCommerce.Support.Api.Endpoints;
using ThreeCommerce.Support.Infrastructure;
using ThreeCommerce.Support.Infrastructure.Sagas;

var builder = WebApplication.CreateBuilder(args);
builder.AddContainerConfig();

builder.AddServiceTelemetry("support");
builder.Services.AddApiProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddValidation();
builder.Services.AddDbContext<SupportDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Database"), o => o.MigrationsHistoryTable("__EFMigrationsHistory", "public")));
builder.Services.AddServiceBus<SupportDbContext>(builder.Configuration, bus =>
{
    // Partitioned by order id: messages for one order are consumed one at a time (see PartitionByOrder).
    bus.AddConsumer<ThreeCommerce.Support.Infrastructure.Consumers.OrderSnapshotConsumer>()
        .Endpoint(e => e.AddConfigureEndpointCallback(
            ThreeCommerce.Support.Infrastructure.Consumers.OrderSnapshotConsumer.PartitionByOrder));
    bus.AddSagaStateMachine<RmaStateMachine, RmaState>()
        .EntityFrameworkRepository(r =>
        {
            r.ExistingDbContext<SupportDbContext>();
            r.UsePostgres();
            r.LockStatementProvider = new MassTransit.EntityFrameworkCoreIntegration.PostgresLockStatementProvider(enableSchemaCaching: false);
        });
});
builder.Services.AddServiceHealth<SupportDbContext>();
builder.Services.AddInternalClaimsAuth(builder.Configuration, builder.Environment);
builder.Services.AddAuditRecorder("support");
// Service-side PEP (ADR-0025): refund-issuing endpoints ask the Identity PDP for payment.refund.
builder.Services.AddPermissionGate(builder.Configuration);
builder.Services.AddStepUpGate(); // refunds need a fresh MFA step-up (ADR-0085)
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ThreeCommerce.BuildingBlocks.Infrastructure.Storage.IObjectStore>(_ =>
    new ThreeCommerce.BuildingBlocks.Infrastructure.Storage.LocalFileObjectStore(
        builder.Configuration["Storage:RootPath"] ?? Path.Combine(builder.Environment.ContentRootPath, "object-store")));

var app = builder.Build();

app.UseApiProblemDetails();
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseAuthentication();
app.UseAuthorization();
app.MapServiceHealth();
app.MapTickets();
app.MapAdminTickets();
app.MapAdminRmas();
app.MapSupportAttachments();

app.Run();

public partial class Program;
