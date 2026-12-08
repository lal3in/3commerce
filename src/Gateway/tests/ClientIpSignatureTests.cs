using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using ThreeCommerce.BuildingBlocks.Observability.ClientIp;
using ThreeCommerce.Gateway.RateLimiting;

namespace ThreeCommerce.Gateway.Tests;

/// <summary>
/// The signed client-IP pair (ADR-0081, audit F-H): what a server-side caller sends and when the gateway believes it.
/// </summary>
public class ClientIpSignatureTests
{
    // The SAME vector as src/Storefront/e2e/client-ip-forwarding.spec.ts — the TypeScript signer must agree.
    private const string VectorKey = "test-client-ip-key-0123456789abcdef0123";
    private static readonly DateTimeOffset VectorTime = DateTimeOffset.FromUnixTimeSeconds(1700000000);

    [Theory]
    [InlineData("203.0.113.7", "1700000000.sgY4Aj40v8HScDqGIT6mFZ2gd-uesiCkcR9ernMYS_4")]
    [InlineData("2001:db8::1", "1700000000.4SKopkWhdWdcu1YDtKYjoRb8oThR-fd3KVM7tNNskrk")]
    public void Signature_matches_the_shared_storefront_vector(string ip, string expected)
    {
        Assert.Equal(expected, TrustedClientIp.Sign(ip, VectorKey, VectorTime));
        Assert.True(TrustedClientIp.TryVerify(ip, expected, VectorKey, VectorTime, TrustedClientIp.DefaultMaxAge, out var verified));
        Assert.Equal(IPAddress.Parse(ip), verified);
    }

    [Fact]
    public void A_fresh_signature_verifies_and_yields_the_normalised_address()
    {
        var signature = TrustedClientIp.Sign("::ffff:203.0.113.7", VectorKey, VectorTime);
        Assert.True(TrustedClientIp.TryVerify("::ffff:203.0.113.7", signature, VectorKey, VectorTime.AddSeconds(119), TrustedClientIp.DefaultMaxAge, out var ip));
        Assert.Equal(IPAddress.Parse("203.0.113.7"), ip);
    }

    [Fact]
    public void A_signature_for_another_address_is_refused()
    {
        var signature = TrustedClientIp.Sign("203.0.113.7", VectorKey, VectorTime);
        Assert.False(TrustedClientIp.TryVerify("203.0.113.8", signature, VectorKey, VectorTime, TrustedClientIp.DefaultMaxAge, out _));
    }

    [Fact]
    public void A_signature_under_another_key_is_refused()
    {
        var signature = TrustedClientIp.Sign("203.0.113.7", "an-attackers-guess-at-the-key-000000000", VectorTime);
        Assert.False(TrustedClientIp.TryVerify("203.0.113.7", signature, VectorKey, VectorTime, TrustedClientIp.DefaultMaxAge, out _));
    }

    [Fact]
    public void A_stale_or_future_signature_is_refused()
    {
        var signature = TrustedClientIp.Sign("203.0.113.7", VectorKey, VectorTime);
        Assert.False(TrustedClientIp.TryVerify("203.0.113.7", signature, VectorKey, VectorTime.AddSeconds(121), TrustedClientIp.DefaultMaxAge, out _));
        Assert.False(TrustedClientIp.TryVerify("203.0.113.7", signature, VectorKey, VectorTime.AddSeconds(-31), TrustedClientIp.DefaultMaxAge, out _));
        Assert.True(TrustedClientIp.TryVerify("203.0.113.7", signature, VectorKey, VectorTime.AddSeconds(-29), TrustedClientIp.DefaultMaxAge, out _));
    }

    [Theory]
    [InlineData(null, "1700000000.x")]
    [InlineData("203.0.113.7", null)]
    [InlineData("not-an-ip", "1700000000.sgY4Aj40v8HScDqGIT6mFZ2gd-uesiCkcR9ernMYS_4")]
    [InlineData("203.0.113.7", "sgY4Aj40v8HScDqGIT6mFZ2gd-uesiCkcR9ernMYS_4")]
    [InlineData("203.0.113.7", "-5.sgY4Aj40v8HScDqGIT6mFZ2gd-uesiCkcR9ernMYS_4")]
    [InlineData("203.0.113.7", "99999999999999999999.abc")]
    public void Malformed_pairs_are_refused(string? ip, string? signature) =>
        Assert.False(TrustedClientIp.TryVerify(ip, signature, VectorKey, VectorTime, TrustedClientIp.DefaultMaxAge, out _));

    [Fact]
    public void The_dev_key_is_the_default_in_Development_only_and_never_trusted_elsewhere()
    {
        var empty = Config();
        Assert.Equal((TrustedClientIp.DevSigningKey, TrustedClientIp.KeyStatus.DevelopmentDefault),
            TrustedClientIp.ResolveKey(empty, Env(Environments.Development)));
        Assert.Equal((null, TrustedClientIp.KeyStatus.Missing), TrustedClientIp.ResolveKey(empty, Env(Environments.Production)));

        var devKey = Config(("ClientIp:SigningKey", TrustedClientIp.DevSigningKey));
        Assert.Equal((null, TrustedClientIp.KeyStatus.DevKeyOutsideDevelopment), TrustedClientIp.ResolveKey(devKey, Env(Environments.Production)));

        Assert.Equal((null, TrustedClientIp.KeyStatus.TooShort),
            TrustedClientIp.ResolveKey(Config(("ClientIp:SigningKey", "short")), Env(Environments.Production)));
        Assert.Equal((VectorKey, TrustedClientIp.KeyStatus.Configured),
            TrustedClientIp.ResolveKey(Config(("ClientIp:SigningKey", VectorKey)), Env(Environments.Production)));
    }

    [Fact]
    public void Scripts_and_Helm_hand_the_storefront_the_same_dev_key()
    {
        // scripts/lib/client-ip.sh feeds CLIENT_IP_SIGNING_KEY to the bare-run / compose storefront; if it drifted, every
        // dev signature would be refused and the storefront would silently fall back to one shared window.
        var script = File.ReadAllText(Path.Combine(RepoRoot(), "scripts", "lib", "client-ip.sh"));
        Assert.Contains($"DEV_CLIENT_IP_SIGNING_KEY=\"{TrustedClientIp.DevSigningKey}\"", script);
        // …and the Development Helm install hands its storefront the same one.
        var helmValues = File.ReadAllText(Path.Combine(RepoRoot(), "deploy", "helm", "3commerce", "values.yaml"));
        Assert.Contains($"devSigningKey: {TrustedClientIp.DevSigningKey}", helmValues);
    }

    [Theory]
    [InlineData("203.0.113.7", "203.0.113.7")]
    [InlineData("::ffff:203.0.113.7", "203.0.113.7")]
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64")]
    [InlineData("2001:db8:1:2:ffff:ffff:ffff:ffff", "2001:db8:1:2::/64")]
    public void Partition_keys_group_IPv6_by_its_64(string ip, string expected) =>
        Assert.Equal(expected, TrustedClientIp.PartitionKey(IPAddress.Parse(ip)));

    [Fact]
    public void Gateway_strips_the_pair_and_believes_only_a_valid_one()
    {
        var signing = new ClientIpSigning(VectorKey, TrustedClientIp.DefaultMaxAge);
        var clock = new FixedClock(VectorTime);

        var genuine = Context("10.1.1.1", "203.0.113.7", TrustedClientIp.Sign("203.0.113.7", VectorKey, VectorTime));
        Run(genuine, signing, clock);
        Assert.Equal(IPAddress.Parse("203.0.113.7"), genuine.Connection.RemoteIpAddress);
        Assert.Equal("signed", genuine.Items[ClientIpMiddleware.SourceItem]);
        Assert.False(genuine.Request.Headers.ContainsKey(TrustedClientIp.IpHeader));
        Assert.False(genuine.Request.Headers.ContainsKey(TrustedClientIp.SignatureHeader));

        var forged = Context("10.1.1.1", "203.0.113.7", "1700000000.forged");
        Run(forged, signing, clock);
        Assert.Equal(IPAddress.Parse("10.1.1.1"), forged.Connection.RemoteIpAddress);
        Assert.Equal("socket", forged.Items[ClientIpMiddleware.SourceItem]);
        Assert.False(forged.Request.Headers.ContainsKey(TrustedClientIp.IpHeader));

        // No key configured: even a correctly signed pair is ignored (and still stripped).
        var keyless = Context("10.1.1.1", "203.0.113.7", TrustedClientIp.Sign("203.0.113.7", VectorKey, VectorTime));
        Run(keyless, new ClientIpSigning(null, TrustedClientIp.DefaultMaxAge), clock);
        Assert.Equal(IPAddress.Parse("10.1.1.1"), keyless.Connection.RemoteIpAddress);
        Assert.False(keyless.Request.Headers.ContainsKey(TrustedClientIp.SignatureHeader));
    }

    private static DefaultHttpContext Context(string peer, string ip, string signature)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(peer);
        context.Request.Headers[TrustedClientIp.IpHeader] = ip;
        context.Request.Headers[TrustedClientIp.SignatureHeader] = signature;
        return context;
    }

    private static void Run(HttpContext context, ClientIpSigning signing, TimeProvider clock) =>
        new ClientIpMiddleware(_ => Task.CompletedTask, signing, clock).InvokeAsync(context).GetAwaiter().GetResult();

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

    private static IHostEnvironment Env(string name) => new TestEnvironment { EnvironmentName = name };

    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "3commerce.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repo root (3commerce.sln) not found");
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class TestEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "gateway-tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
