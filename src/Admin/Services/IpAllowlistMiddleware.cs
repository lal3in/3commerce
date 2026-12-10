using System.Net;
using ThreeCommerce.BuildingBlocks.Observability.ClientIp;

namespace ThreeCommerce.Admin.Services;

/// <summary>
/// Admin network posture (ADR-0019, ADR-0084): only allowlisted client addresses reach the app, checked before auth.
/// <c>Admin:AllowedIPs</c> = comma-separated IPs / CIDRs, or <c>*</c> for any address. It FAILS CLOSED (audit F-L):
/// an empty list means no restriction ONLY in Development; anywhere else it denies every request until configured.
/// The client is <c>Connection.RemoteIpAddress</c> AFTER <c>UseTrustedForwardedHeaders</c> (ADR-0081) — the real
/// operator behind a trusted proxy, the socket peer otherwise — normalised so IPv4-mapped IPv6 matches IPv4 entries.
/// </summary>
public sealed class IpAllowlistMiddleware(RequestDelegate next, AdminIpAllowlist allowlist, ILogger<IpAllowlistMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var remote = context.Connection.RemoteIpAddress;
        if (allowlist.Allows(remote))
        {
            await next(context);
            return;
        }

        logger.LogWarning("Admin access denied for {Ip}", remote);
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsync("Forbidden");
    }
}

/// <summary>The parsed <c>Admin:AllowedIPs</c> policy (a malformed entry fails the start, never silently opens or closes).</summary>
public sealed class AdminIpAllowlist
{
    public const string ConfigKey = "Admin:AllowedIPs";

    private readonly IReadOnlyList<IPAddress> _addresses;
    private readonly IReadOnlyList<System.Net.IPNetwork> _networks;

    public enum Mode
    {
        /// <summary>Only the listed addresses / networks.</summary>
        Listed,

        /// <summary><c>*</c>: every address (logged as a warning outside Development).</summary>
        Any,

        /// <summary>Empty list in Development: no restriction (bare-run, compose dev, kind dev).</summary>
        OpenInDevelopment,

        /// <summary>Empty list anywhere else: every request is refused until the list is configured.</summary>
        DenyAll,
    }

    public Mode Policy { get; }

    private AdminIpAllowlist(Mode policy, IReadOnlyList<IPAddress> addresses, IReadOnlyList<System.Net.IPNetwork> networks)
    {
        Policy = policy;
        _addresses = addresses;
        _networks = networks;
    }

    public static AdminIpAllowlist Parse(string? configured, bool development)
    {
        var entries = (configured ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (entries.Length == 0)
        {
            return new AdminIpAllowlist(development ? Mode.OpenInDevelopment : Mode.DenyAll, [], []);
        }

        if (entries.Contains("*"))
        {
            return new AdminIpAllowlist(Mode.Any, [], []);
        }

        var addresses = new List<IPAddress>();
        var networks = new List<System.Net.IPNetwork>();
        foreach (var entry in entries)
        {
            if (entry.Contains('/', StringComparison.Ordinal))
            {
                if (!System.Net.IPNetwork.TryParse(entry, out var network))
                {
                    throw new InvalidOperationException($"{ConfigKey} entry '{entry}' is not a CIDR network (bits after the prefix must be zero).");
                }

                networks.Add(network);
            }
            else if (IPAddress.TryParse(entry, out var address))
            {
                addresses.Add(TrustedClientIp.Normalize(address));
            }
            else
            {
                throw new InvalidOperationException($"{ConfigKey} entry '{entry}' is not an IP address, a CIDR network or '*'.");
            }
        }

        return new AdminIpAllowlist(Mode.Listed, addresses, networks);
    }

    public bool Allows(IPAddress? remote)
    {
        switch (Policy)
        {
            case Mode.Any or Mode.OpenInDevelopment:
                return true;
            case Mode.DenyAll:
                return false;
        }

        if (remote is null)
        {
            return false;
        }

        var ip = TrustedClientIp.Normalize(remote);
        return _addresses.Any(a => a.Equals(ip)) || _networks.Any(n => n.Contains(ip));
    }

    /// <summary>Registers the parsed policy and logs it once at startup (warning for <c>*</c>, error for deny-all).</summary>
    public static AdminIpAllowlist Register(WebApplicationBuilder builder)
    {
        var allowlist = Parse(builder.Configuration[ConfigKey], builder.Environment.IsDevelopment());
        builder.Services.AddSingleton(allowlist);
        return allowlist;
    }

    public void LogPolicy(ILogger logger)
    {
        switch (Policy)
        {
            case Mode.Any:
                logger.LogWarning("{Key} is '*': the admin console accepts connections from ANY address. Restrict it to the operators' networks.", ConfigKey);
                break;
            case Mode.DenyAll:
                logger.LogError("{Key} is empty outside Development: every admin request is refused (fail closed). Set it to the operators' IPs/CIDRs, or '*' to open it deliberately.", ConfigKey);
                break;
            case Mode.OpenInDevelopment:
                logger.LogInformation("{Key} is empty: no address restriction (Development only).", ConfigKey);
                break;
            default:
                logger.LogInformation("{Key}: {Count} address(es)/network(s) allowed.", ConfigKey, _addresses.Count + _networks.Count);
                break;
        }
    }
}
