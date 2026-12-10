using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using OpenTelemetry.Metrics;

namespace ThreeCommerce.BuildingBlocks.Observability;

/// <summary>
/// The process's readiness as a metric (audit C3, ADR-0089) — the source of the "Service down" and "Service not ready"
/// alerts. ASP.NET Core's health-check publisher runs every registered check (the same set <c>/health/ready</c> answers
/// with: the service's database and the MassTransit bus) every <see cref="Period"/> and this publisher records:
/// <list type="bullet">
/// <item><c>service_health_ready</c> — 1 when the report is Healthy or Degraded (what <c>/health/ready</c> answers 200
/// for), 0 when Unhealthy. It doubles as the heartbeat: a process that is gone stops exporting it, which is how the
/// alert sees a crashed or stopped service without a scrape target list.</item>
/// <item><c>service_health_check_ready{check}</c> — the same per check, so the alert names what failed.</item>
/// </list>
/// A process with no checks (the gateway, Admin, SupplierPortal) reports Healthy every period: a pure heartbeat.
/// </summary>
public static class HealthMetrics
{
    public const string MeterName = "3commerce.health";

    /// <summary>How often the checks run and the gauge is refreshed (the OTLP export interval is 60 s by default).</summary>
    public static readonly TimeSpan Period = TimeSpan.FromSeconds(30);

    private static readonly Meter Meter = new(MeterName);

    private static readonly Gauge<int> Ready = Meter.CreateGauge<int>(
        "service_health_ready",
        description: "1 when the process's health checks (database, message bus) pass — what /health/ready answers 200 for — else 0.");

    private static readonly Gauge<int> CheckReady = Meter.CreateGauge<int>(
        "service_health_check_ready",
        description: "1 when this health check passes (Healthy or Degraded), else 0.");

    /// <summary>Registers the publisher (idempotent) and adds the meter to the OTel pipeline.</summary>
    public static IServiceCollection AddHealthMetrics(this IServiceCollection services)
    {
        services.AddHealthChecks();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IHealthCheckPublisher, HealthMetricsPublisher>());
        services.Configure<HealthCheckPublisherOptions>(options =>
        {
            options.Delay = TimeSpan.FromSeconds(5);
            options.Period = Period;
        });
        services.ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddMeter(MeterName));
        return services;
    }

    /// <summary>Records one report (the publisher's whole job; public for tests).</summary>
    public static void Record(HealthReport report)
    {
        Ready.Record(IsReady(report.Status) ? 1 : 0);
        foreach (var (name, entry) in report.Entries)
        {
            CheckReady.Record(IsReady(entry.Status) ? 1 : 0, new KeyValuePair<string, object?>("check", name));
        }
    }

    private static bool IsReady(HealthStatus status) => status != HealthStatus.Unhealthy;

    private sealed class HealthMetricsPublisher : IHealthCheckPublisher
    {
        public Task PublishAsync(HealthReport report, CancellationToken cancellationToken)
        {
            Record(report);
            return Task.CompletedTask;
        }
    }
}
