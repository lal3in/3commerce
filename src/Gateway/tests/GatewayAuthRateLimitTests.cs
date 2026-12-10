using System.Net;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Observability.ClientIp;

namespace ThreeCommerce.Gateway.Tests;

/// <summary>
/// The whole gateway pipeline (ADR-0081, audit F-H): one shopper hammering login can't lock out another, a browser's
/// own X-Forwarded-For is ignored, a configured proxy's is honoured, and one account can't be brute-forced from many
/// addresses. Identity is pointed at a closed port, so an admitted request ends in a 502/503 — anything but the 429
/// these tests look for.
/// </summary>
public class GatewayAuthRateLimitTests
{
    private const string Key = "test-client-ip-key-0123456789abcdef0123";
    private const string PeerHeader = "X-Test-Socket-Peer";

    [Fact]
    public async Task Thirty_one_bad_logins_from_shopper_A_do_not_block_shopper_B()
    {
        using var gateway = Gateway();
        var client = gateway.CreateClient();

        // All through ONE storefront server (same socket peer) — the shoppers differ only by the signed address.
        for (var i = 0; i < 30; i++)
        {
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await Login(client, "10.0.0.20", signedAs: "203.0.113.10", $"a{i}@x.io")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(client, "10.0.0.20", signedAs: "203.0.113.10", "a30@x.io")).StatusCode);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await Login(client, "10.0.0.20", signedAs: "203.0.113.11", "b@x.io")).StatusCode);
    }

    [Fact]
    public async Task A_browsers_own_X_Forwarded_For_is_ignored_without_a_configured_proxy()
    {
        using var gateway = Gateway();
        var client = gateway.CreateClient();

        // Every request claims a fresh address; none is believed, so they all share the socket peer's window.
        for (var i = 0; i < 30; i++)
        {
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await Login(client, "198.51.100.5", forwardedFor: $"192.0.2.{i}", email: $"x{i}@x.io")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(client, "198.51.100.5", forwardedFor: "192.0.2.200", email: "y@x.io")).StatusCode);
    }

    [Fact]
    public async Task A_forged_signature_is_ignored()
    {
        using var gateway = Gateway();
        var client = gateway.CreateClient();

        for (var i = 0; i < 30; i++)
        {
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await Login(client, "10.0.0.20", signedAs: $"203.0.113.{i}", email: $"f{i}@x.io", key: "not-the-gateways-key-00000000000000000")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(client, "10.0.0.20", signedAs: "203.0.113.99", email: "g@x.io", key: "not-the-gateways-key-00000000000000000")).StatusCode);
    }

    [Fact]
    public async Task A_configured_proxys_X_Forwarded_For_names_the_client()
    {
        using var gateway = Gateway(("ForwardedHeaders:KnownNetworks:0", "10.0.0.0/8"));
        var client = gateway.CreateClient();

        for (var i = 0; i < 31; i++)
        {
            await Login(client, "10.0.0.7", forwardedFor: "6.6.6.6, 203.0.113.50", email: $"p{i}@x.io");
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(client, "10.0.0.7", forwardedFor: "203.0.113.50", email: "q@x.io")).StatusCode);
        // Another client behind the same ingress has its own window; the left-hand (client-claimed) entry was never used.
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await Login(client, "10.0.0.7", forwardedFor: "203.0.113.51", email: "r@x.io")).StatusCode);
    }

    [Fact]
    public async Task One_account_cannot_be_brute_forced_from_many_addresses()
    {
        using var gateway = Gateway();
        var client = gateway.CreateClient();

        for (var i = 0; i < 10; i++)
        {
            Assert.NotEqual(HttpStatusCode.TooManyRequests, (await Login(client, "10.0.0.20", signedAs: $"203.0.113.{100 + i}", email: "Victim@X.io")).StatusCode);
        }

        // An 11th address, the same account in another casing: refused. Another account from that address: fine.
        Assert.Equal(HttpStatusCode.TooManyRequests, (await Login(client, "10.0.0.20", signedAs: "203.0.113.200", email: " victim@x.io")).StatusCode);
        Assert.NotEqual(HttpStatusCode.TooManyRequests, (await Login(client, "10.0.0.20", signedAs: "203.0.113.201", email: "someone@x.io")).StatusCode);
    }

    [Theory]
    [InlineData("/api/identity/mfa/step-up")]
    [InlineData("/api/identity/mfa/challenge")]
    [InlineData("/api/identity/verify-email")]
    [InlineData("/api/identity/convert-guest")]
    [InlineData("/api/identity/password-reset/confirm")]
    [InlineData("/api/identity/password")] // audit F-O: the forced password change
    [InlineData("/api/catalog/storefronts/0193a8f0-0000-7000-8000-000000000001/access")] // ADR-0083 password gate
    public async Task The_other_identity_mutations_share_the_tight_window(string path)
    {
        using var gateway = Gateway();
        var client = gateway.CreateClient();

        for (var i = 0; i < 30; i++)
        {
            await Send(client, path, "198.51.100.9", $"{{\"email\":\"m{i}@x.io\",\"token\":\"t\",\"code\":\"1\"}}");
        }

        Assert.Equal(HttpStatusCode.TooManyRequests, (await Send(client, path, "198.51.100.9", "{\"token\":\"t\"}")).StatusCode);
    }

    private static WebApplicationFactory<Program> Gateway(params (string Key, string Value)[] settings)
    {
        var all = new Dictionary<string, string?>
        {
            ["ClientIp:SigningKey"] = Key,
            ["RateLimiting:Backend"] = "InMemory",
            ["RateLimiting:AuthPermitLimit"] = "30",
            ["RateLimiting:AccountPermitLimit"] = "10",
            ["ReverseProxy:Clusters:identity:Destinations:d1:Address"] = "http://127.0.0.1:9/",
            ["ReverseProxy:Clusters:identity:HealthCheck:Active:Enabled"] = "false",
            ["Identity:BaseUrl"] = "http://127.0.0.1:9",
            ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "",
        };
        foreach (var (key, value) in settings)
        {
            all[key] = value;
        }

        return new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            foreach (var (key, value) in all)
            {
                builder.UseSetting(key, value);
            }

            // TestServer has no socket: the test names the peer, ahead of the gateway's own pipeline.
            builder.ConfigureTestServices(services => services.AddSingleton<IStartupFilter, SocketPeerFilter>());
        });
    }

    private static Task<HttpResponseMessage> Login(
        HttpClient client, string peer, string? signedAs = null, string email = "a@x.io", string? forwardedFor = null, string key = Key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/identity/login")
        {
            Content = new StringContent($"{{\"email\":\"{email}\",\"password\":\"wrong-password\"}}", Encoding.UTF8, "application/json"),
        };
        request.Headers.Add(PeerHeader, peer);
        if (signedAs is not null)
        {
            TrustedClientIp.AddTo(request, IPAddress.Parse(signedAs), key, DateTimeOffset.UtcNow);
        }

        if (forwardedFor is not null)
        {
            request.Headers.Add("X-Forwarded-For", forwardedFor);
        }

        return client.SendAsync(request);
    }

    private static Task<HttpResponseMessage> Send(HttpClient client, string path, string peer, string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        request.Headers.Add(PeerHeader, peer);
        request.Headers.Add("Cookie", "3c_session=s-" + Guid.NewGuid());
        return client.SendAsync(request);
    }

    private sealed class SocketPeerFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((HttpContext context, RequestDelegate nextDelegate) =>
            {
                if (context.Request.Headers.TryGetValue(PeerHeader, out var peer))
                {
                    context.Connection.RemoteIpAddress = IPAddress.Parse(peer.ToString());
                    context.Request.Headers.Remove(PeerHeader);
                }

                return nextDelegate(context);
            });
            next(app);
        };
    }
}
