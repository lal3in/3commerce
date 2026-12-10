using System.Net;
using ThreeCommerce.PortalTests;
using ThreeCommerce.SupplierPortal.Services;
using static ThreeCommerce.PortalTests.PortalForms;

namespace ThreeCommerce.SupplierPortal.Tests;

/// <summary>
/// Audit F-L / F-O (ADR-0084), unit lane: the Supplier Portal's sign-in, sign-out and forced password change against a
/// fake gateway — the same guarantees as the admin console.
/// </summary>
public sealed class SupplierSessionTests
{
    private const string Email = "supplier@example.test";

    [Fact]
    public async Task Login_and_logout_without_an_antiforgery_token_are_refused_with_400()
    {
        var gateway = new FakeGateway();
        using var factory = new PortalFactory<SupplierGatewayClient>(gateway);
        var browser = factory.Browser();

        var login = await PostAsync(browser, "/auth/login", token: null, ("email", Email), ("password", FakeGateway.Password));
        Assert.Equal(HttpStatusCode.BadRequest, login.StatusCode);
        Assert.Empty(gateway.Paths(HttpMethod.Post));

        Assert.Equal("/", Location(await SignInAsync(browser, Email)));
        Assert.Equal(HttpStatusCode.BadRequest, (await PostAsync(browser, "/auth/logout", token: null)).StatusCode);
        Assert.DoesNotContain("/api/identity/logout", gateway.Paths(HttpMethod.Post));
    }

    [Fact]
    public async Task Logout_revokes_the_Identity_session_so_the_old_token_is_refused()
    {
        var gateway = new FakeGateway();
        using var factory = new PortalFactory<SupplierGatewayClient>(gateway);
        var browser = factory.Browser();
        await SignInAsync(browser, Email);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/")).StatusCode);

        // The sign-out form's token is issued to the signed-in supplier (antiforgery runs after authentication).
        var token = await AntiforgeryTokenAsync(browser, "/login");
        Assert.Equal("/login", Location(await PostAsync(browser, "/auth/logout", token)));

        var revoke = Assert.Single(gateway.Calls, c => c.Path == "/api/identity/logout");
        Assert.Equal("3c_session=tok-1", revoke.Cookie);
        Assert.Equal(HttpStatusCode.Found, (await browser.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task A_session_revoked_at_Identity_signs_the_portal_out_on_the_next_request()
    {
        var gateway = new FakeGateway();
        using var factory = new PortalFactory<SupplierGatewayClient>(gateway);
        var browser = factory.Browser();
        await SignInAsync(browser, Email);

        gateway.Revoked["tok-1"] = true;

        Assert.Equal(HttpStatusCode.Found, (await browser.GetAsync("/")).StatusCode);
    }

    [Fact]
    public async Task An_operator_reset_password_must_be_changed_before_the_portal_opens()
    {
        var gateway = new FakeGateway();
        gateway.MustChange[Email] = true;
        using var factory = new PortalFactory<SupplierGatewayClient>(gateway);
        var browser = factory.Browser();

        Assert.Equal("/change-password", Location(await SignInAsync(browser, Email)));
        Assert.Equal(HttpStatusCode.Found, (await browser.GetAsync("/")).StatusCode);

        var token = await AntiforgeryTokenAsync(browser, "/change-password");
        var changed = await PostAsync(browser, "/auth/change-password", token,
            ("currentPassword", FakeGateway.Password), ("newPassword", "a-new-passphrase"), ("confirmPassword", "a-new-passphrase"));

        Assert.Equal("/", Location(changed));
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/")).StatusCode);
    }
}
