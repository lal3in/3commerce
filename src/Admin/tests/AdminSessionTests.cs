using System.Net;
using ThreeCommerce.Admin.Services;
using ThreeCommerce.PortalTests;
using static ThreeCommerce.PortalTests.PortalForms;

namespace ThreeCommerce.Admin.Tests;

/// <summary>
/// Audit F-L / F-O (ADR-0084), unit lane: the admin's sign-in, sign-out and forced password change against a fake
/// gateway. Sign-out revokes the Identity session; a session revoked elsewhere signs the console out on the next request;
/// the forms are antiforgery-bound; an operator-reset password must be changed before the console opens.
/// </summary>
public sealed class AdminSessionTests
{
    private const string Email = "ops@example.test";

    [Fact]
    public async Task Login_and_logout_without_an_antiforgery_token_are_refused_with_400()
    {
        var gateway = new FakeGateway();
        using var factory = new PortalFactory<GatewayClient>(gateway);
        var browser = factory.Browser();

        var login = await PostAsync(browser, "/auth/login", token: null, ("email", Email), ("password", FakeGateway.Password));
        Assert.Equal(HttpStatusCode.BadRequest, login.StatusCode);
        Assert.Empty(gateway.Paths(HttpMethod.Post)); // never reached Identity: no login CSRF

        Assert.Equal(HttpStatusCode.Found, (await SignInAsync(browser, Email)).StatusCode);
        var logout = await PostAsync(browser, "/auth/logout", token: null);
        Assert.Equal(HttpStatusCode.BadRequest, logout.StatusCode); // no forced sign-out from another site
        Assert.DoesNotContain("/api/identity/logout", gateway.Paths(HttpMethod.Post));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task Logout_revokes_the_Identity_session_so_the_old_token_is_refused()
    {
        var gateway = new FakeGateway();
        using var factory = new PortalFactory<GatewayClient>(gateway);
        var browser = factory.Browser();

        var signIn = await SignInAsync(browser, Email);
        Assert.Equal("/", Location(signIn));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/")).StatusCode);

        var token = await AntiforgeryTokenAsync(browser, "/login");
        var logout = await PostAsync(browser, "/auth/logout", token);
        Assert.Equal("/login", Location(logout));

        // Identity was told: POST /api/identity/logout with the session that cookie carried — that token is now dead.
        var revoke = Assert.Single(gateway.Calls, c => c.Path == "/api/identity/logout");
        Assert.Equal("3c_session=tok-1", revoke.Cookie);
        Assert.True(gateway.Revoked.ContainsKey("tok-1"));
        Assert.Equal(HttpStatusCode.Found, (await browser.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task A_session_revoked_at_Identity_signs_the_console_out_on_the_next_request()
    {
        var gateway = new FakeGateway();
        using var factory = new PortalFactory<GatewayClient>(gateway);
        var browser = factory.Browser();
        await SignInAsync(browser, Email);

        gateway.Revoked["tok-1"] = true; // e.g. an operator reset the password, or the user signed out elsewhere

        var after = await browser.GetAsync("/");
        Assert.Equal(HttpStatusCode.Found, after.StatusCode);
        Assert.StartsWith("/login", after.Headers.Location!.PathAndQuery);
    }

    [Fact]
    public async Task An_operator_reset_password_must_be_changed_before_the_console_opens()
    {
        var gateway = new FakeGateway();
        gateway.MustChange[Email] = true;
        using var factory = new PortalFactory<GatewayClient>(gateway);
        var browser = factory.Browser();

        var signIn = await SignInAsync(browser, Email);
        Assert.Equal("/change-password", Location(signIn));
        Assert.Equal(HttpStatusCode.Found, (await browser.GetAsync("/")).StatusCode); // not signed in yet

        var token = await AntiforgeryTokenAsync(browser, "/change-password");
        Assert.Equal(HttpStatusCode.BadRequest,
            (await PostAsync(browser, "/auth/change-password", token: null, ("currentPassword", FakeGateway.Password))).StatusCode);

        var mismatch = await PostAsync(browser, "/auth/change-password", token,
            ("currentPassword", FakeGateway.Password), ("newPassword", "a-new-passphrase"), ("confirmPassword", "something-else"));
        Assert.Equal("/change-password?error=mismatch", Location(mismatch));

        var wrong = await PostAsync(browser, "/auth/change-password", token,
            ("currentPassword", "not-the-temp"), ("newPassword", "a-new-passphrase"), ("confirmPassword", "a-new-passphrase"));
        Assert.Equal("/change-password?error=rejected", Location(wrong));

        var changed = await PostAsync(browser, "/auth/change-password", token,
            ("currentPassword", FakeGateway.Password), ("newPassword", "a-new-passphrase"), ("confirmPassword", "a-new-passphrase"));
        Assert.Equal("/", Location(changed));
        Assert.Contains(gateway.Calls, c => c.Method == HttpMethod.Put && c.Path == "/api/identity/password" && c.Cookie == "3c_session=tok-1");
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task A_change_password_post_without_a_parked_session_goes_back_to_sign_in()
    {
        using var factory = new PortalFactory<GatewayClient>(new FakeGateway());
        var browser = factory.Browser();
        var token = await AntiforgeryTokenAsync(browser, "/change-password");

        var response = await PostAsync(browser, "/auth/change-password", token,
            ("currentPassword", FakeGateway.Password), ("newPassword", "a-new-passphrase"), ("confirmPassword", "a-new-passphrase"));

        Assert.Equal("/login?error=4", Location(response));
    }

    [Fact]
    public async Task A_non_admin_sign_in_ends_the_session_it_opened()
    {
        var gateway = new FakeGateway { AdminProbeSucceeds = false };
        using var factory = new PortalFactory<GatewayClient>(gateway);
        var browser = factory.Browser();

        Assert.Equal("/login?error=2", Location(await SignInAsync(browser, Email)));
        Assert.True(gateway.Revoked.ContainsKey("tok-1"));
    }
}
