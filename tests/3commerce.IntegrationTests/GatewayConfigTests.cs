using System.Text.Json;

namespace ThreeCommerce.IntegrationTests;

public sealed class GatewayConfigTests
{
    // Every cluster gets the 30 s activity timeout, except the named long-running admin operations (ADR-0087): the
    // sample catalog import runs inside its request and can take longer on a 10k-product DB, so its single route has a
    // cluster of its own with a longer limit instead of raising every catalog request's.
    private static readonly Dictionary<string, string> LongRunningClusters = new() { ["catalog-import"] = "00:05:00" };

    private static string ExpectedActivityTimeout(string cluster) =>
        LongRunningClusters.TryGetValue(cluster, out var timeout) ? timeout : "00:00:30";

    [Fact]
    public void Gateway_clusters_have_production_health_load_balancing_and_timeout_policy()
    {
        using var json = LoadGatewayJson("appsettings.json");
        var clusters = json.RootElement.GetProperty("ReverseProxy").GetProperty("Clusters");

        foreach (var cluster in clusters.EnumerateObject())
        {
            Assert.Equal("PowerOfTwoChoices", cluster.Value.GetProperty("LoadBalancingPolicy").GetString());

            var activeHealth = cluster.Value.GetProperty("HealthCheck").GetProperty("Active");
            Assert.True(activeHealth.GetProperty("Enabled").GetBoolean());
            Assert.Equal("/health/ready", activeHealth.GetProperty("Path").GetString());
            Assert.Equal("ConsecutiveFailures", activeHealth.GetProperty("Policy").GetString());
            Assert.Equal("00:00:10", activeHealth.GetProperty("Interval").GetString());
            Assert.Equal("00:00:03", activeHealth.GetProperty("Timeout").GetString());

            Assert.Equal(ExpectedActivityTimeout(cluster.Name), cluster.Value.GetProperty("HttpRequest").GetProperty("ActivityTimeout").GetString());
        }
    }

    // The long timeout reaches exactly one operation: POST /api/catalog/admin/import-runs, on the catalog service.
    [Fact]
    public void Only_the_catalog_import_route_uses_the_long_running_cluster()
    {
        using var json = LoadGatewayJson("appsettings.json");
        var proxy = json.RootElement.GetProperty("ReverseProxy");
        var routes = proxy.GetProperty("Routes").EnumerateObject()
            .Where(r => LongRunningClusters.ContainsKey(r.Value.GetProperty("ClusterId").GetString()!))
            .ToList();

        var route = Assert.Single(routes);
        Assert.Equal("catalog-import", route.Value.GetProperty("ClusterId").GetString());
        Assert.Equal("/api/catalog/admin/import-runs", route.Value.GetProperty("Match").GetProperty("Path").GetString());
        Assert.Equal(new[] { "POST" }, route.Value.GetProperty("Match").GetProperty("Methods").EnumerateArray().Select(m => m.GetString() ?? "").ToArray());

        var clusters = proxy.GetProperty("Clusters");
        Assert.Equal(
            clusters.GetProperty("catalog").GetProperty("Destinations").GetRawText(),
            clusters.GetProperty("catalog-import").GetProperty("Destinations").GetRawText());
    }

    [Fact]
    public void Container_gateway_config_preserves_the_same_cluster_policy_conventions()
    {
        using var baseJson = LoadGatewayJson("appsettings.json");
        using var containerJson = LoadGatewayJson("appsettings.Container.json");
        var baseClusters = baseJson.RootElement.GetProperty("ReverseProxy").GetProperty("Clusters");
        var containerClusters = containerJson.RootElement.GetProperty("ReverseProxy").GetProperty("Clusters");

        Assert.Equal(baseClusters.EnumerateObject().Select(c => c.Name).Order(), containerClusters.EnumerateObject().Select(c => c.Name).Order());

        foreach (var cluster in containerClusters.EnumerateObject())
        {
            Assert.Equal("PowerOfTwoChoices", cluster.Value.GetProperty("LoadBalancingPolicy").GetString());
            Assert.Equal("/health/ready", cluster.Value.GetProperty("HealthCheck").GetProperty("Active").GetProperty("Path").GetString());
            Assert.Equal(ExpectedActivityTimeout(cluster.Name), cluster.Value.GetProperty("HttpRequest").GetProperty("ActivityTimeout").GetString());
        }
    }

    [Fact]
    public void Gateway_program_keeps_service_health_endpoints_internal_only()
    {
        var root = FindRepositoryRoot();
        var program = File.ReadAllText(Path.Combine(root, "src", "Gateway", "Program.cs"));

        Assert.Contains("Service health endpoints are internal-only", program);
        Assert.Contains("path.StartsWith(\"/api/\"", program);
        Assert.Contains("path.Contains(\"/health\"", program);
        Assert.Contains("StatusCodes.Status404NotFound", program);
    }

    // Every route's catch-all strips /api/{service}, so /api/identity/internal/introspection and
    // /api/identity/internal/authz/decide (the PDP) used to answer from the public origin. The live twin is
    // e2e-verify L4b.
    [Fact]
    public void Gateway_program_keeps_service_internal_endpoints_off_the_public_origin()
    {
        var root = FindRepositoryRoot();
        var program = File.ReadAllText(Path.Combine(root, "src", "Gateway", "Program.cs"));

        Assert.Contains("Service-to-service endpoints are internal-only too", program);
        Assert.Contains("path.Split('/', StringSplitOptions.RemoveEmptyEntries)", program);
        Assert.Contains("string.Equals(segments[2], \"internal\", StringComparison.OrdinalIgnoreCase)", program);

        // The block must run before the proxy, in the same early middleware as the health guard.
        Assert.True(
            program.IndexOf("Service-to-service endpoints are internal-only too", StringComparison.Ordinal)
                < program.IndexOf("app.MapReverseProxy()", StringComparison.Ordinal),
            "the /internal block must precede MapReverseProxy");

        // Only Identity serves /internal routes today; none is meant to be public.
        foreach (var service in Directory.GetDirectories(Path.Combine(root, "src", "Services")))
        {
            foreach (var file in Directory.GetFiles(Path.Combine(service, "Api"), "*.cs", SearchOption.AllDirectories))
            {
                var source = File.ReadAllText(file);
                if (source.Contains("\"/internal/", StringComparison.Ordinal))
                {
                    Assert.Contains(".ExcludeFromDescription()", source);
                }
            }
        }
    }

    private static JsonDocument LoadGatewayJson(string fileName)
    {
        var root = FindRepositoryRoot();
        var path = Path.Combine(root, "src", "Gateway", fileName);
        return JsonDocument.Parse(File.ReadAllText(path));
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "3commerce.sln")))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        throw new InvalidOperationException("Could not locate repository root from test output directory.");
    }
}
