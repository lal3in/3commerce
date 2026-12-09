using System.Net;
using Microsoft.Extensions.Configuration;
using ThreeCommerce.BuildingBlocks.Observability.ClientIp;

namespace ThreeCommerce.Gateway.Tests;

/// <summary>Which proxies' X-Forwarded-For a host believes (ADR-0081).</summary>
public class TrustedForwardedHeadersTests
{
    [Fact]
    public void Nothing_configured_trusts_no_proxy()
    {
        // ASP.NET's middleware would trust EVERY peer with empty lists — so this must mean "middleware off".
        var settings = TrustedForwardedHeaders.Read(Config());
        Assert.False(settings.TrustsAnyProxy);
        Assert.Equal(1, settings.ForwardLimit);
    }

    [Fact]
    public void Arrays_and_comma_lists_both_parse()
    {
        var settings = TrustedForwardedHeaders.Read(Config(
            ("ForwardedHeaders:KnownNetworks:0", "10.0.0.0/8"),
            ("ForwardedHeaders:KnownNetworks:1", "172.16.0.0/12, 192.168.0.0/16"),
            ("ForwardedHeaders:KnownProxies", "::ffff:10.1.2.3"),
            ("ForwardedHeaders:ForwardLimit", "2")));

        Assert.True(settings.TrustsAnyProxy);
        Assert.Equal(3, settings.Networks.Count);
        Assert.Equal(IPAddress.Parse("10.1.2.3"), Assert.Single(settings.Proxies));
        Assert.Equal(2, settings.ForwardLimit);
    }

    [Theory]
    [InlineData("ForwardedHeaders:KnownNetworks:0", "10.0.0.0/33")]
    [InlineData("ForwardedHeaders:KnownProxies:0", "ingress")]
    [InlineData("ForwardedHeaders:ForwardLimit", "0")]
    public void A_malformed_entry_fails_the_start(string key, string value) =>
        Assert.Throws<InvalidOperationException>(() => TrustedForwardedHeaders.Read(Config((key, value))));

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();
}
