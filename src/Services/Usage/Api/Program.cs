using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Configuration;
using ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;
using ThreeCommerce.BuildingBlocks.Infrastructure.Observability;
using ThreeCommerce.BuildingBlocks.Infrastructure.Scheduling;
using ThreeCommerce.BuildingBlocks.Infrastructure.Web;
using ThreeCommerce.Usage.Api.Endpoints;
using ThreeCommerce.Usage.Infrastructure;
using ThreeCommerce.Usage.Infrastructure.Consumers;
using ThreeCommerce.Usage.Infrastructure.Scheduling;

var builder = WebApplication.CreateBuilder(args);
builder.AddContainerConfig();

builder.AddServiceTelemetry("usage");
builder.Services.AddApiProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddValidation();
builder.Services.AddDbContext<UsageDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Database"), o => o.MigrationsHistoryTable("__EFMigrationsHistory", "public")));
builder.Services.AddServiceBus<UsageDbContext>(builder.Configuration, bus =>
{
    // Payments' outcome of each overage / auto-load charge (usage_charge_failure_feedback).
    bus.AddConsumer<UsageBalanceChargeSettledConsumer>();
    bus.AddConsumer<UsageBalanceChargeFailedConsumer>();

    // An auto top-up with no saved card is skipped; a card reported resumes it (owner decision 2026-11-06, jobmgr_3_settlement).
    bus.AddConsumer<UsageBalanceAutoLoadSkippedConsumer>();
    bus.AddConsumer<UsageBalancePaymentMethodReadyConsumer>();
    bus.AddConsumer<UsageEmailChangedConsumer>(); // a user's verified email changed: re-key their balances (audit F-Q, ADR-0099)
});
builder.Services.AddServiceHealth<UsageDbContext>();
builder.Services.AddAuditRecorder("usage"); // admin mutations audit through the bus outbox (audit E5, ADR-0098)
builder.Services.AddInternalClaimsAuth(builder.Configuration, builder.Environment);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<UsageService>();

// Auto-close due usage periods on a cron (mt7_5), recording each run as a JobRun. Gated by
// Scheduling:Enabled (default on) so integration tests — which boot many hosts in one process — can leave
// Quartz's process-global scheduler off.
builder.Services.AddScoped<IJobRunStore, EfJobRunStore<UsageDbContext>>();
builder.Services.AddScoped<IScheduleOverrideStore, EfScheduleOverrideStore<UsageDbContext>>();
if (builder.Configuration.GetValue("Scheduling:Enabled", true))
{
    builder.Services.AddScheduledJobs(builder.Configuration, "usage", jobs => jobs.Add<UsagePeriodCloseScheduledJob>("usage-period-close", "0 0 * * * ?"));
}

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
app.MapUsage();
app.Run();

public partial class Program;
