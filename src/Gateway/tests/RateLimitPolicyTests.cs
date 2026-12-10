using System.Net;
using System.Text;
using Microsoft.AspNetCore.Http;
using ThreeCommerce.Gateway.RateLimiting;

namespace ThreeCommerce.Gateway.Tests;

/// <summary>Which windows a request lands in (ADR-0044 + ADR-0081, audit F-F/F-H).</summary>
public class RateLimitPolicyTests
{
    private static readonly RateLimitOptions Options = new() { AuthPermitLimit = 30, AccountPermitLimit = 10, AnyPermitLimit = 1000 };

    [Theory]
    [InlineData("/api/identity/login", AuthRoute.Login)]
    [InlineData("/api/identity/register", AuthRoute.Register)]
    [InlineData("/api/identity/convert-guest", AuthRoute.ConvertGuest)]
    [InlineData("/api/identity/verify-email", AuthRoute.VerifyEmail)]
    [InlineData("/api/identity/password-reset/request", AuthRoute.PasswordResetRequest)]
    [InlineData("/api/identity/password-reset/confirm", AuthRoute.PasswordResetConfirm)]
    [InlineData("/api/identity/mfa/challenge", AuthRoute.MfaChallenge)]
    [InlineData("/api/identity/mfa/step-up", AuthRoute.MfaStepUp)]
    // Audit F-O: the forced password change re-proves the current password, so it is throttled like a login.
    [InlineData("/api/identity/password", AuthRoute.PasswordChange)]
    // Casing and doubled slashes can't dodge the auth window.
    [InlineData("/API/Identity/LOGIN", AuthRoute.Login)]
    [InlineData("//api//identity//login", AuthRoute.Login)]
    [InlineData("/api/identity/mfa//step-up", AuthRoute.MfaStepUp)]
    // ADR-0083: the storefront password gate is guessable like a login, so it shares the tight window.
    [InlineData("/api/catalog/storefronts/0193a8f0-0000-7000-8000-000000000001/access", AuthRoute.StorefrontUnlock)]
    [InlineData("//API/Catalog/Storefronts/x//ACCESS", AuthRoute.StorefrontUnlock)]
    [InlineData("/api/catalog/storefronts/public", AuthRoute.None)]
    // Everything else is the permissive window.
    [InlineData("/api/identity/me", AuthRoute.None)]
    [InlineData("/api/identity/mfa/status", AuthRoute.None)]
    [InlineData("/api/identity/mfa/enroll/confirm", AuthRoute.None)]
    [InlineData("/api/catalog/login", AuthRoute.None)]
    [InlineData("/api/identity", AuthRoute.None)]
    [InlineData("/", AuthRoute.None)]
    public void Classifies_every_unauthenticated_identity_mutation(string path, AuthRoute expected) =>
        Assert.Equal(expected, RateLimitPolicy.ClassifyAuthRoute(path));

    [Fact]
    public void Auth_routes_get_the_client_window_plus_the_account_window()
    {
        var context = Request("/api/identity/login", "203.0.113.7");
        var decisions = RateLimitPolicy.Resolve(context, Options, "e:abc");

        Assert.Equal(2, decisions.Count);
        Assert.Equal(new RateLimitPolicy.Decision("auth:t1:s1:203.0.113.7", "auth", 30, TimeSpan.FromMinutes(1)), decisions[0]);
        // Tenant-wide: the same account from another storefront or another IP shares this window.
        Assert.Equal(new RateLimitPolicy.Decision("acct:t1:e:abc", "account", 10, TimeSpan.FromMinutes(1)), decisions[1]);
    }

    [Fact]
    public void Routes_without_an_account_and_ordinary_routes_get_only_the_client_window()
    {
        var verify = RateLimitPolicy.Resolve(Request("/api/identity/verify-email", "203.0.113.7"), Options, accountKey: null);
        Assert.Equal("auth:t1:s1:203.0.113.7", Assert.Single(verify).Key);

        var browse = RateLimitPolicy.Resolve(Request("/api/catalog/products", "203.0.113.7"), Options, "e:ignored");
        var only = Assert.Single(browse);
        Assert.Equal(("any:t1:s1:203.0.113.7", 1000), (only.Key, only.PermitLimit));
    }

    [Fact]
    public void IPv6_clients_are_keyed_by_their_64()
    {
        var a = RateLimitPolicy.Resolve(Request("/api/identity/login", "2001:db8:1:2::a"), Options)[0].Key;
        var b = RateLimitPolicy.Resolve(Request("/api/identity/login", "2001:db8:1:2::b"), Options)[0].Key;
        Assert.Equal(a, b);
    }

    [Theory]
    [InlineData("auth:t:s:ip", 30)]
    [InlineData("acct:t:e:abc", 10)]
    [InlineData("any:t:s:ip", 1000)]
    public void The_in_process_limiter_uses_the_same_limits(string key, int expected) =>
        Assert.Equal(expected, RateLimitPolicy.PermitLimitForKey(key, Options));

    [Theory]
    [InlineData("""{"email":"Ada@Example.com","password":"x"}""", "Ada@Example.com")]
    [InlineData("""{"Email":"a@x.io"}""", "a@x.io")]
    // Identity's binder reads the LAST case-insensitive match; the gateway must count that same account.
    [InlineData("""{"email":"decoy@x.io","EMAIL":"victim@x.io"}""", "victim@x.io")]
    [InlineData("""{"email":"escaped@x.io"}""", "escaped@x.io")]
    [InlineData("""{"password":"x"}""", null)]
    [InlineData("""{"email":42}""", null)]
    [InlineData("""["a@x.io"]""", null)]
    [InlineData("not json", null)]
    [InlineData("", null)]
    public void Reads_the_email_Identity_will_bind(string body, string? expected) =>
        Assert.Equal(expected, AccountIdentifier.ExtractEmail(Encoding.UTF8.GetBytes(body)));

    [Fact]
    public async Task The_account_key_is_a_hash_of_the_normalised_email_and_the_body_is_left_for_the_proxy()
    {
        var one = Request("/api/identity/login", "203.0.113.7", """{"email":"  Ada@Example.COM ","password":"x"}""");
        var two = Request("/api/identity/login", "203.0.113.8", """{"email":"ada@example.com","password":"y"}""");

        var keyOne = await AccountIdentifier.ResolveAsync(one, AuthRoute.Login);
        var keyTwo = await AccountIdentifier.ResolveAsync(two, AuthRoute.Login);

        Assert.NotNull(keyOne);
        Assert.Equal(keyOne, keyTwo);
        Assert.DoesNotContain("ada", keyOne, StringComparison.OrdinalIgnoreCase); // hashed, never the address
        // The proxy forwards the original bytes.
        Assert.Equal(0, one.Request.Body.Position);
        Assert.Equal("""{"email":"  Ada@Example.COM ","password":"x"}""", await new StreamReader(one.Request.Body).ReadToEndAsync());
    }

    [Fact]
    public async Task Oversized_bodies_get_no_account_key_and_stay_intact()
    {
        var big = "{\"email\":\"a@x.io\",\"pad\":\"" + new string('x', AccountIdentifier.MaxBodyBytes) + "\"}";
        var context = Request("/api/identity/login", "203.0.113.7", big, sendLength: false);

        Assert.Null(await AccountIdentifier.ResolveAsync(context, AuthRoute.Login));
        Assert.Equal(big, await new StreamReader(context.Request.Body).ReadToEndAsync());
    }

    [Fact]
    public async Task The_MFA_steps_are_keyed_by_session()
    {
        var context = Request("/api/identity/mfa/step-up", "203.0.113.7");
        context.Request.Headers.Cookie = "3c_session=tok-123";
        var key = await AccountIdentifier.ResolveAsync(context, AuthRoute.MfaStepUp);
        Assert.StartsWith("s:", key);
        Assert.DoesNotContain("tok-123", key);

        Assert.Null(await AccountIdentifier.ResolveAsync(Request("/api/identity/mfa/challenge", "203.0.113.7"), AuthRoute.MfaChallenge));
    }

    private static DefaultHttpContext Request(string path, string ip, string? body = null, bool sendLength = true)
    {
        var context = new DefaultHttpContext();
        context.Request.Method = "POST";
        context.Request.Path = path;
        context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        context.Request.Headers["X-3C-Tenant-Id"] = "t1";
        context.Request.Headers["X-3C-Storefront-Id"] = "s1";
        if (body is not null)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentType = "application/json";
            if (sendLength)
            {
                context.Request.ContentLength = bytes.Length;
            }
        }

        return context;
    }
}
