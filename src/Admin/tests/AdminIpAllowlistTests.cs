using System.Net;
using ThreeCommerce.Admin.Services;
using ThreeCommerce.PortalTests;

namespace ThreeCommerce.Admin.Tests;

/// <summary>
/// Audit F-L (ADR-0084), unit lane: <c>Admin:AllowedIPs</c> fails closed outside Development, <c>*</c> opens it
/// deliberately, malformed entries stop the start, and the client checked is the real one behind a TRUSTED proxy only
/// (ADR-0081 forwarded-headers semantics).
/// </summary>
public sealed class AdminIpAllowlistTests
{
    [Theory]
    [InlineData(null, true, AdminIpAllowlist.Mode.OpenInDevelopment)]
    [InlineData("", false, AdminIpAllowlist.Mode.DenyAll)]
    [InlineData(" , ", false, AdminIpAllowlist.Mode.DenyAll)]
    [InlineData("*", false, AdminIpAllowlist.Mode.Any)]
    [InlineData("10.0.0.0/8, *", false, AdminIpAllowlist.Mode.Any)]
    [InlineData("203.0.113.7", false, AdminIpAllowlist.Mode.Listed)]
    public void The_policy_follows_the_list_and_the_environment(string? configured, bool development, AdminIpAllowlist.Mode expected) =>
        Assert.Equal(expected, AdminIpAllowlist.Parse(configured, development).Policy);

    [Fact]
    public void An_empty_list_outside_Development_refuses_everyone()
    {
        var allowlist = AdminIpAllowlist.Parse("", development: false);
        Assert.False(allowlist.Allows(IPAddress.Loopback));
        Assert.False(allowlist.Allows(IPAddress.Parse("203.0.113.7")));
        Assert.False(allowlist.Allows(null));
    }

    [Theory]
    [InlineData("203.0.113.7", true)]
    [InlineData("::ffff:203.0.113.7", true)] // IPv4-mapped (dual-stack Kestrel) matches the IPv4 entry
    [InlineData("10.20.30.40", true)]
    [InlineData("2001:db8::1", true)]
    [InlineData("203.0.113.8", false)]
    [InlineData("192.168.1.1", false)]
    [InlineData("2001:db9::1", false)]
    public void Listed_addresses_and_networks_match(string remote, bool allowed)
    {
        var allowlist = AdminIpAllowlist.Parse("203.0.113.7, 10.0.0.0/8, 2001:db8::/32", development: false);
        Assert.Equal(allowed, allowlist.Allows(IPAddress.Parse(remote)));
    }

    [Theory]
    [InlineData("not-an-ip")]
    [InlineData("10.0.0.0/8x")]
    [InlineData("10.0.0.0/33")]
    public void A_malformed_entry_fails_loudly(string configured) =>
        Assert.Throws<InvalidOperationException>(() => AdminIpAllowlist.Parse(configured, development: false));

    [Fact]
    public async Task Production_with_no_allowlist_answers_403_and_the_health_probe_still_passes()
    {
        using var factory = new PortalFactory<GatewayClient>(new FakeGateway(), "Production");
        var client = factory.Browser();

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/login")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health")).StatusCode);
    }

    [Fact]
    public async Task Production_with_a_star_is_open()
    {
        using var factory = new PortalFactory<GatewayClient>(new FakeGateway(), "Production", (AdminIpAllowlist.ConfigKey, "*"));
        Assert.Equal(HttpStatusCode.OK, (await factory.Browser().GetAsync("/login")).StatusCode);
    }

    [Theory]
    [InlineData("10.0.0.1", "203.0.113.5", HttpStatusCode.OK)]          // trusted proxy: the forwarded client is checked
    [InlineData("10.0.0.2", "203.0.113.5", HttpStatusCode.Forbidden)]   // untrusted peer: X-Forwarded-For is ignored
    [InlineData("10.0.0.1", "198.51.100.9", HttpStatusCode.Forbidden)]  // trusted proxy, client not listed
    [InlineData("203.0.113.9", null, HttpStatusCode.OK)]                // direct connection from a listed network
    public async Task The_client_checked_is_the_real_one_behind_a_trusted_proxy_only(string peer, string? forwardedFor, HttpStatusCode expected)
    {
        using var factory = new PortalFactory<GatewayClient>(new FakeGateway(), "Production",
            (AdminIpAllowlist.ConfigKey, "203.0.113.0/24"),
            ("ForwardedHeaders:KnownProxies:0", "10.0.0.1"));
        var client = factory.Browser();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/login");
        request.Headers.Add(PortalFactory<GatewayClient>.PeerHeader, peer);
        if (forwardedFor is not null)
        {
            request.Headers.Add("X-Forwarded-For", forwardedFor);
        }

        Assert.Equal(expected, (await client.SendAsync(request)).StatusCode);
    }
}
