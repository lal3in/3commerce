using MassTransit;
using Microsoft.EntityFrameworkCore;
using OpenTelemetry.Metrics;
using ThreeCommerce.BuildingBlocks.Infrastructure.Audit;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Authz;
using ThreeCommerce.BuildingBlocks.Infrastructure.Configuration;
using ThreeCommerce.BuildingBlocks.Infrastructure.Messaging;
using ThreeCommerce.BuildingBlocks.Infrastructure.Observability;
using ThreeCommerce.BuildingBlocks.Infrastructure.Redis;
using ThreeCommerce.BuildingBlocks.Infrastructure.Scheduling;
using ThreeCommerce.BuildingBlocks.Infrastructure.Web;
using ThreeCommerce.Payments.Api;
using ThreeCommerce.Payments.Api.Endpoints;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Domain.Xero;
using ThreeCommerce.Payments.Infrastructure;
using ThreeCommerce.Payments.Infrastructure.Consumers;
using ThreeCommerce.Payments.Infrastructure.Idempotency;
using ThreeCommerce.Payments.Infrastructure.Providers;
using ThreeCommerce.Payments.Infrastructure.Providers.Afterpay;
using ThreeCommerce.Payments.Infrastructure.Providers.Mock;
using ThreeCommerce.Payments.Infrastructure.Providers.PayPal;
using ThreeCommerce.Payments.Infrastructure.Providers.Polar;
using ThreeCommerce.Payments.Infrastructure.Providers.Stripe;
using ThreeCommerce.Payments.Infrastructure.Scheduling;
using ThreeCommerce.Payments.Infrastructure.Xero;

var builder = WebApplication.CreateBuilder(args);
builder.AddContainerConfig();

builder.AddServiceTelemetry("payments");
// Redis webhook-dedupe fast-path (ADR-0044). No-op when ConnectionStrings:Redis is unset — the
// WebhookInbox in Postgres remains the exactly-once source of truth.
builder.AddRedis();
builder.Services.AddSingleton<IDedupeStore, RedisDedupeStore>();
builder.Services.AddApiProblemDetails();
builder.Services.AddOpenApi();
builder.Services.AddValidation();
builder.Services.AddDbContext<PaymentsDbContext>(options =>
    options.UseNpgsql(builder.Configuration.GetConnectionString("Database"), o => o.MigrationsHistoryTable("__EFMigrationsHistory", "public")));
builder.Services.AddServiceBus<PaymentsDbContext>(builder.Configuration, bus =>
{
    bus.AddConsumer<AuthorizePaymentConsumer>();
    bus.AddConsumer<ExecuteRefundConsumer>();
    bus.AddConsumer<PaymentsOrderCancelledConsumer>(); // a cancelled order's intent is voided, a late success refunded (ADR-0076)
    bus.AddConsumer<PaymentsSubscriptionReversalConsumer>(); // a full refund / lost chargeback ends the subscription (ADR-0096)
    bus.AddConsumer<RefundPostingConsumer>();
    bus.AddConsumer<SubscriptionRequestedConsumer>();
    bus.AddConsumer<UsageOverageChargeConsumer>();
    bus.AddConsumer<UsageAutoLoadChargeConsumer>();
    bus.AddConsumer<StorefrontLedgerConfigConsumer>(); // projects storefront ledger account codes (phase 2)
    bus.AddConsumer<StorefrontDuplicatedConsumer>(); // clone per-storefront payment accounts on duplication (ADR-0042)
    bus.AddConsumer<ShippingLabelPurchasedConsumer>(); // carrier-cost accrual (phase 1)
    bus.AddConsumer<OrderCostsRecognizedConsumer>(); // COGS accrual per supplier (phase 1)
    bus.AddConsumer<ReturnedGoodsValuedConsumer>(); // RMA disposition: COGS reversal / write-off reclass (phase 1)
    bus.AddConsumer<EuDistanceSaleCopyConsumer>(); // the sellers' EU distance-sales running total, for renewals (ADR-0063 § 16)
    bus.AddConsumer<PaymentsEmailChangedConsumer>(); // a user's verified email changed: re-key subscriptions/charges/vault (audit F-Q, ADR-0099)
    bus.AddConsumer<PaymentCustomerEmailConsumer>(); // backfill tool's payment-customer-email sends (payment_customer_email_backfill)
});
builder.Services.AddServiceHealth<PaymentsDbContext>();
builder.Services.AddInternalClaimsAuth(builder.Configuration, builder.Environment);
builder.Services.AddAuditRecorder("payments");
// Service-side PEP (ADR-0025): refund-issuing endpoints ask the Identity PDP for payment.refund.
builder.Services.AddPermissionGate(builder.Configuration);
// Step-up MFA before refunds, payment-account changes, webhook secrets and payout bank approval (ADR-0085, D7).
builder.Services.AddStepUpGate();

builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddScoped<PaymentEventProcessor>();
builder.Services.AddScoped<CancelledOrderPayments>(); // orphan payments (cancelled orders): book, then refund (ADR-0076)
// payments_webhook_unmatched_total{outcome} / payments_webhook_unmatched_backlog — webhooks that overtook their
// payment intent (ADR-0075) — plus payment/refund outcomes and the ledger trial balance (PaymentOutcomeMetrics), all on
// the 3commerce.payments meter; the alert rules are ADR-0089.
builder.Services.ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddMeter(PaymentWebhookMetrics.MeterName));
builder.Services.AddScoped<WebhookSecretService>();
builder.Services.AddScoped<WebhookRegistrationService>();
builder.Services.AddScoped<SubscriptionService>();
builder.Services.AddScoped<UsageChargeBilling>(); // usage charges: charge, post, dun + retry (usage_charge_failure_feedback)
builder.Services.AddScoped<PaymentCustomerEmailBackfill>(); // records a backfilled vault email (payment_customer_email_backfill)

// Scheduled jobs (mt6_3): Quartz fires the daily Xero journal post; each run is recorded as a JobRun.
// The scheduler is gated by Scheduling:Enabled (default on) so integration tests — which boot many
// hosts in one process — can leave it off and avoid Quartz's process-global scheduler/logging state.
builder.Services.AddScoped<IJobRunStore, EfJobRunStore<PaymentsDbContext>>();
builder.Services.AddScoped<IScheduleOverrideStore, EfScheduleOverrideStore<PaymentsDbContext>>();
if (builder.Configuration.GetValue("Scheduling:Enabled", true))
{
    builder.Services.AddScheduledJobs(builder.Configuration, "payments", jobs => jobs
        .Add<DailyJournalScheduledJob>("daily-journal", "0 0 2 * * ?")
        .Add<SubscriptionAutoRenewJob>("subscription-auto-renew", "0 0/15 * * * ?")
        .Add<UsageChargeRetryJob>("usage-charge-retry", "0 30 * * * ?")
        // payments_ledger_imbalance_minor{currency}: the trial balance behind the "Ledger out of balance" alert (ADR-0089).
        .Add<LedgerTrialBalanceJob>(LedgerTrialBalanceJob.JobName, LedgerTrialBalanceJob.Cron));
}
builder.Services.AddSingleton<IXeroClient, LoggingXeroClient>();
builder.Services.AddScoped<DailyJournalJob>();

// Payment providers (ADR-0039): a keyed registry + 3-mode gate replaces the startup singleton.
// Adapters self-register as IPaymentProvider by lowercase ProviderKey; the registry resolves by
// account provider and applies the LocalMock|Sandbox|Production gate (fail-closed). The boot guard
// refuses a non-Development host that is mis-configured onto the mock/email path.
PaymentModeGuard.EnsureProductionSafe(builder.Configuration, builder.Environment);
builder.Services.AddScoped<PaymentModeResolver>();
builder.Services.AddScoped<PaymentSecretResolver>();
builder.Services.AddScoped<IPaymentProviderRegistry, PaymentProviderRegistry>();
builder.Services.AddScoped<IIdempotencyGuard, IdempotencyGuard>();

// pay_3 (ADR-0039): the LocalMock adapter is MockEmailPaymentProvider — it simulates the six
// MockScenario outcomes and, on every authorize/refund, publishes a TEST-ONLY MockPaymentCaptured
// event (redacted payload) that the Notifications worker renders as a "TEST ONLY / MOCK PAYMENT"
// email to Payments:MockEmailTo. In Sandbox the registry wraps the real adapter to also emit it;
// Production never emits it (PaymentModeGuard refuses the mock/email config at boot, above). Scoped
// so the capture publish rides the consumer's transactional outbox. FakePaymentProvider stays as
// the deterministic core it composes.
builder.Services.AddScoped<IMockPaymentCapture, MockPaymentCapture>();
builder.Services.AddScoped<IPaymentProvider, MockEmailPaymentProvider>(); // ProviderKey "mock"

builder.Services.AddSingleton<IPaymentProvider, StripePaymentProvider>(); // ProviderKey "stripe"

// pay_4 PSP adapters (ADR-0039): sandbox-ready skeletons behind the same seam, self-registered by
// lowercase ProviderKey and resolved per account by the registry; each is production-gated by the
// secret resolver (mode-appropriate creds + sandbox/production base URL). Apple/Google Pay are NOT
// adapters — they are PaymentMethodKind values tokenized through the account's PSP.
builder.Services.AddSingleton<IPaymentProvider, PolarPaymentProvider>();     // ProviderKey "polar"
builder.Services.AddSingleton<IPaymentProvider, PayPalPaymentProvider>();    // ProviderKey "paypal"
builder.Services.AddSingleton<IPaymentProvider, AfterpayPaymentProvider>();  // ProviderKey "afterpay"

var app = builder.Build();

app.UseApiProblemDetails();
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseAuthentication();
app.UseAuthorization();
app.MapServiceHealth();
app.MapWebhooks();
app.MapWebhookSecretAdmin();
app.MapAdmin();
app.MapAdminXero();
app.MapXeroMappings();
app.MapPaymentAccounts();
app.MapSupplierPayouts();
app.MapCustomerPaymentMethods();
app.MapMandates();
app.MapBillingSchedules();
app.MapSubscriptions();
app.MapUsageCharges(); // usage_charge_pay_page: the customer's "complete payment" page for an unpaid usage charge
app.MapJobRuns();
if (app.Configuration.GetValue("Scheduling:Enabled", true))
{
    app.MapJobControl(); // JobControlService is only registered when the scheduler is enabled
}

await ChartOfAccountsSeeder.SeedAsync(app);

app.Run();

public partial class Program;
