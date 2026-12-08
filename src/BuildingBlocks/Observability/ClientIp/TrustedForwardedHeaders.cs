using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ThreeCommerce.BuildingBlocks.Observability.ClientIp;

/// <summary>
/// <c>X-Forwarded-For</c> honoured ONLY from the proxies a deployment names (ADR-0081): <c>ForwardedHeaders:KnownProxies</c>
/// (addresses) and <c>ForwardedHeaders:KnownNetworks</c> (CIDRs), <c>ForwardedHeaders:ForwardLimit</c> hops (default 1).
/// ASP.NET's built-in loopback defaults are CLEARED: on a bare-run dev host the browser is loopback too, so trusting
/// loopback would let any browser pick its own rate-limit key. With nothing configured (bare-run, compose) the
/// header is ignored and the socket peer is the client. Helm sets the cluster networks the ingress forwards from.
/// </summary>
public static class TrustedForwardedHeaders
{
    public const string SectionName = "ForwardedHeaders";

    public static IServiceCollection AddTrustedForwardedHeaders(this IServiceCollection services, IConfiguration configuration)
    {
        var settings = Read(configuration);
        services.AddSingleton(settings);
        services.Configure<ForwardedHeadersOptions>(options => Apply(options, settings));
        return services;
    }

    /// <summary>
    /// Adds the middleware ONLY when a proxy or network is configured: ASP.NET's ForwardedHeadersMiddleware trusts EVERY
    /// peer when both lists are empty, so "nothing configured" must mean "no middleware", not "empty lists".
    /// </summary>
    public static IApplicationBuilder UseTrustedForwardedHeaders(this IApplicationBuilder app)
    {
        var settings = app.ApplicationServices.GetRequiredService<Settings>();
        return settings.TrustsAnyProxy ? app.UseForwardedHeaders() : app;
    }

    /// <summary>Parsed settings; a malformed entry fails the start loudly rather than silently trusting nothing/everything.</summary>
    public sealed record Settings(IReadOnlyList<IPAddress> Proxies, IReadOnlyList<System.Net.IPNetwork> Networks, int ForwardLimit)
    {
        public bool TrustsAnyProxy => Proxies.Count > 0 || Networks.Count > 0;
    }

    public static Settings Read(IConfiguration configuration)
    {
        var section = configuration.GetSection(SectionName);
        var proxies = Entries(section.GetSection("KnownProxies"))
            .Select(p => IPAddress.TryParse(p, out var ip)
                ? TrustedClientIp.Normalize(ip)
                : throw new InvalidOperationException($"{SectionName}:KnownProxies entry '{p}' is not an IP address."))
            .ToList();
        var networks = Entries(section.GetSection("KnownNetworks"))
            .Select(n => System.Net.IPNetwork.TryParse(n, out var net)
                ? net
                : throw new InvalidOperationException($"{SectionName}:KnownNetworks entry '{n}' is not a CIDR network."))
            .ToList();
        var limit = section.GetValue<int?>("ForwardLimit") ?? 1;
        if (limit < 1)
        {
            throw new InvalidOperationException($"{SectionName}:ForwardLimit must be at least 1.");
        }

        return new Settings(proxies, networks, limit);
    }

    public static void Apply(ForwardedHeadersOptions options, Settings settings)
    {
        options.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
        options.ForwardLimit = settings.ForwardLimit;
        options.KnownProxies.Clear();
        options.KnownIPNetworks.Clear();
        foreach (var proxy in settings.Proxies)
        {
            options.KnownProxies.Add(proxy);
        }

        foreach (var network in settings.Networks)
        {
            options.KnownIPNetworks.Add(network);
        }
    }

    // Accept both an array (KnownNetworks:0, :1 …, what env vars / Helm render) and one comma-separated string.
    private static IEnumerable<string> Entries(IConfigurationSection section)
    {
        var values = section.GetChildren().Select(c => c.Value).ToList();
        if (section.Value is { } single)
        {
            values.Add(single);
        }

        return values
            .Where(v => !string.IsNullOrWhiteSpace(v))
            .SelectMany(v => v!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
    }
}
