using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ThreeCommerce.BuildingBlocks.Observability.ClientIp;

/// <summary>
/// For a server-side gateway caller (the Admin and Supplier Portal sign-in endpoints): stamps the browser's address —
/// after this host's own trusted-proxy step — onto an outgoing gateway request as the signed pair (ADR-0081), so the
/// gateway's auth window is per operator, not one window for everyone signing in through this server.
/// </summary>
public sealed class ClientIpSigner(string? key, TimeProvider clock)
{
    public bool Enabled => key is not null;

    public void Stamp(HttpRequestMessage request, HttpContext caller) =>
        TrustedClientIp.AddTo(request, caller.Connection.RemoteIpAddress, key, clock.GetUtcNow());
}

public static class ClientIpSignerExtensions
{
    /// <summary>
    /// Trusted-proxy <c>X-Forwarded-For</c> (<see cref="TrustedForwardedHeaders"/>) + a <see cref="ClientIpSigner"/> with this
    /// host's <c>ClientIp:SigningKey</c> (Development falls back to the committed dev key; see <see cref="TrustedClientIp.ResolveKey"/>).
    /// </summary>
    public static WebApplicationBuilder AddClientIpSigning(this WebApplicationBuilder builder)
    {
        builder.Services.AddTrustedForwardedHeaders(builder.Configuration);
        var (key, status) = TrustedClientIp.ResolveKey(builder.Configuration, builder.Environment);
        builder.Services.AddSingleton(sp =>
        {
            if (key is null)
            {
                sp.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ClientIpSigner)).LogWarning(
                    "Sign-in requests carry no signed client IP ({Status}): set ClientIp:SigningKey — ADR-0081", status);
            }

            return new ClientIpSigner(key, TimeProvider.System);
        });
        return builder;
    }
}
