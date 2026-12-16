using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.IdentityModel.JsonWebTokens;
using ThreeCommerce.Gateway.Auth;

namespace ThreeCommerce.Gateway.Tests;

/// <summary>
/// The gateway half of step-up MFA (ADR-0085, audit B6): the internal-claims JWT carries the Identity session's MFA posture
/// (<c>mfa</c>) beside <c>auth_time</c>, and a successful second-factor verification (step-up, login challenge, enrolment
/// confirm) drops the session's cached introspection — so the retried sensitive action carries the NEW auth_time instead
/// of the cached one for up to a minute. A failed verification keeps the cache.
/// </summary>
public class StepUpClaimsTests
{
    private const string Token = "opaque-session-token";

    [Fact]
    public async Task The_minted_claims_carry_the_mfa_posture_and_auth_time()
    {
        var identity = new FakeIdentity { StrongAuthAt = DateTimeOffset.FromUnixTimeSeconds(1_765_000_000), Posture = "enrolled" };
        var middleware = Middleware(identity, out var minted);

        await middleware.InvokeAsync(Request("GET", "/api/payments/admin/ledger/accounts"));

        var jwt = new JsonWebToken(minted.Single());
        Assert.Equal("enrolled", jwt.GetClaim("mfa").Value);
        Assert.Equal("1765000000", jwt.GetClaim("auth_time").Value);
        Assert.Equal("pwd otp", jwt.GetClaim("amr").Value);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(null, false)] // an older Identity that does not report the flag: never platform staff
    public async Task Only_a_platform_admin_principal_gets_the_platform_admin_claim(bool? reported, bool minted)
    {
        // Audit D3 (ADR-0093): the explicit Principal.IsPlatformAdmin flag — never the admin role — is what lets a caller
        // act for another tenant. The role claim stays "admin" either way.
        var identity = new FakeIdentity { Posture = "none", IsPlatformAdmin = reported };
        var middleware = Middleware(identity, out var claims);

        await middleware.InvokeAsync(Request("GET", "/api/ordering/admin/orders"));

        var jwt = new JsonWebToken(claims.Single());
        Assert.Equal("admin", jwt.GetClaim("role").Value);
        Assert.Equal(minted, jwt.TryGetClaim("platform_admin", out var flag) && flag.Value == "true");
    }

    [Theory]
    [InlineData("/api/identity/mfa/step-up")]
    [InlineData("/api/identity/mfa/challenge")]
    [InlineData("/api/identity/mfa/enroll/confirm")]
    public async Task A_successful_verification_drops_the_cached_session(string verification)
    {
        var identity = new FakeIdentity { StrongAuthAt = DateTimeOffset.FromUnixTimeSeconds(1_765_000_000), Posture = "enrolled" };
        var middleware = Middleware(identity, out var minted);

        await middleware.InvokeAsync(Request("GET", "/api/identity/admin/rbac/roles"));
        identity.StrongAuthAt = DateTimeOffset.FromUnixTimeSeconds(1_765_000_600);

        await middleware.InvokeAsync(Request("GET", "/api/identity/admin/rbac/roles"));
        Assert.Equal(1, identity.Calls); // cached
        Assert.Equal("1765000000", new JsonWebToken(minted[^1]).GetClaim("auth_time").Value);

        await middleware.InvokeAsync(Request("POST", verification, status: 200));
        await middleware.InvokeAsync(Request("POST", "/api/identity/admin/rbac/roles"));

        Assert.Equal("1765000600", new JsonWebToken(minted[^1]).GetClaim("auth_time").Value);
    }

    [Fact]
    public async Task A_failed_verification_keeps_the_cache()
    {
        var identity = new FakeIdentity { StrongAuthAt = null, Posture = "enrolled" };
        var middleware = Middleware(identity, out _);

        await middleware.InvokeAsync(Request("GET", "/api/identity/admin/rbac/roles"));
        await middleware.InvokeAsync(Request("POST", "/api/identity/mfa/step-up", status: 401));
        await middleware.InvokeAsync(Request("GET", "/api/identity/admin/rbac/roles"));

        Assert.Equal(1, identity.Calls);
    }

    private static SessionAuthMiddleware Middleware(FakeIdentity identity, out List<string> minted)
    {
        var captured = new List<string>();
        minted = captured;
        var key = ECDsa.Create(ECCurve.NamedCurves.nistP256).ExportPkcs8PrivateKeyPem();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["InternalAuth:PrivateKey"] = key }).Build();
        return new SessionAuthMiddleware(
            context =>
            {
                if (context.Request.Headers.TryGetValue(SessionAuthMiddleware.ClaimsHeader, out var claims))
                {
                    captured.Add(claims.ToString());
                }

                context.Response.StatusCode = context.Items["status"] is int status ? status : 200;
                return Task.CompletedTask;
            },
            new MemoryCache(new MemoryCacheOptions()),
            new SingleClientFactory(identity),
            new InternalClaimsMinter(config, new TestEnvironment()),
            NullLogger<SessionAuthMiddleware>.Instance);
    }

    private static DefaultHttpContext Request(string method, string path, int status = 200)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method;
        context.Request.Path = path;
        context.Request.Headers.Cookie = $"{SessionAuthMiddleware.CookieName}={Token}";
        context.Items["status"] = status;
        return context;
    }

    private sealed class FakeIdentity : HttpMessageHandler
    {
        public DateTimeOffset? StrongAuthAt { get; set; }

        public string? Posture { get; set; }

        public bool? IsPlatformAdmin { get; set; }

        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    sessionId = Guid.CreateVersion7(),
                    userId = Guid.CreateVersion7(),
                    tenantId = Guid.CreateVersion7(),
                    role = "admin",
                    email = "op@example.test",
                    expiresAt = DateTimeOffset.UtcNow.AddDays(1),
                    strongAuthAt = StrongAuthAt,
                    amr = StrongAuthAt is null ? "pwd" : "pwd otp",
                    mfaPosture = Posture,
                    isPlatformAdmin = IsPlatformAdmin,
                }),
            });
        }
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { BaseAddress = new Uri("http://identity") };
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Production";
        public string ApplicationName { get; set; } = "gateway-tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
