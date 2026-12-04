using System.Runtime.CompilerServices;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Integration tests boot many real service hosts in one process. Quartz's logging is a process-global
/// static (<c>Quartz.Logging.LogProvider</c>); the mt6_3 job scheduler (and, before ADR-0073, Ordering's in-memory
/// saga scheduler) tie it to one host's ILoggerFactory, which is then disposed when that host is —
/// poisoning the next host's scheduler start with an ObjectDisposedException. Disabling Quartz's global
/// logging here (it is noise in tests) severs that tie so schedulers start cleanly across hosts.
/// GOTCHA: this does NOT cover the DI Quartz of the mt6_3 job scheduler (<c>AddScheduledJobs</c>) — building its
/// scheduler re-binds the provider to the host's ILoggerFactory. So every fixture that boots a host with scheduled jobs
/// (Payments, Usage, Marketing, since ADR-0073 Ordering and since ADR-0078 Fulfillment) must set <c>Scheduling:Enabled=false</c>.
/// </summary>
internal static class QuartzTestLogging
{
    [ModuleInitializer]
    internal static void Disable() => Quartz.Logging.LogProvider.IsDisabled = true;
}
