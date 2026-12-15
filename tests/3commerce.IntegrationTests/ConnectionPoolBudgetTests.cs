using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// The Postgres connection budget (ADR-0087, audit C6 / ops 19). Every service process holds an Npgsql pool per
/// connection string, and the pool default is 100: 14 databases could ask for 1,400 connections of a server allowing
/// 300 (a heavy Playwright run hit 53300 "too many connections"). So every service connection string caps its pool,
/// and the caps of every deployment shape — bare-run, containers (compose and Helm read appsettings.Container.json),
/// the PgBouncer overlay and the Helm migrator — add up to well under max_connections.
/// </summary>
public sealed class ConnectionPoolBudgetTests
{
    /// <summary>Slots kept free for GlitchTip, pgAdmin, migrations, psql and the superuser-reserved connections.</summary>
    private const int Headroom = 60;

    [Theory]
    [InlineData("appsettings.json")]
    [InlineData("appsettings.Container.json")]
    public void Every_service_caps_its_pool_and_the_caps_fit_max_connections(string file)
    {
        var root = RepositoryRoot();
        var pools = ServiceSettings(root, file)
            .Select(path => (path, conn: DatabaseConnectionString(path)))
            .ToList();

        Assert.Equal(ServiceDatabases(root).Count, pools.Count);
        foreach (var (path, conn) in pools)
        {
            Assert.True(
                conn.Contains("Maximum Pool Size", StringComparison.OrdinalIgnoreCase),
                $"{Path.GetRelativePath(root, path)}: the Database connection string must set Maximum Pool Size (the Npgsql default is 100)");
        }

        var total = pools.Sum(p => new NpgsqlConnectionStringBuilder(p.conn).MaxPoolSize);
        var maxConnections = MaxConnections(root, "docker-compose.infra.yml");
        Assert.True(
            total <= maxConnections - Headroom,
            $"{file}: the service pools add up to {total}, over max_connections {maxConnections} minus {Headroom} headroom");
        Assert.Equal(maxConnections, MaxConnections(root, "docker-compose.db.yml"));
    }

    [Fact]
    public void Helm_pods_and_the_pgbouncer_overlay_keep_the_same_budget()
    {
        var root = RepositoryRoot();

        // Helm: one replica per service (services.yaml), each with the container appsettings' cap; the migrate
        // initContainer's connection string (_helpers.tpl) is capped as well.
        var services = File.ReadAllText(Path.Combine(root, "deploy", "helm", "3commerce", "templates", "services.yaml"));
        var helpers = File.ReadAllText(Path.Combine(root, "deploy", "helm", "3commerce", "templates", "_helpers.tpl"));
        Assert.Contains("3commerce.replicasLine", services); // default 1 (replicas.<name> overrides; audit C4)
        Assert.Contains("{{ else }}1{{ end -}}", helpers);
        // both the dev (`_dev` password) and the Secret ($(DB_PASSWORD)) variants of the connection string carry the cap
        var connHost = Regex.Matches(helpers, @"(?m)^Host=postgres[^\n]*$");
        Assert.Equal(2, connHost.Count);
        Assert.All(connHost, m => Assert.Matches(@";Maximum Pool Size=\d+$", m.Value));
        var infra = File.ReadAllText(Path.Combine(root, "deploy", "helm", "3commerce", "templates", "infra.yaml"));
        var helmMax = int.Parse(Regex.Match(infra, @"""max_connections=(\d+)""").Groups[1].Value);
        var containerTotal = ServiceSettings(root, "appsettings.Container.json")
            .Sum(p => new NpgsqlConnectionStringBuilder(DatabaseConnectionString(p)).MaxPoolSize);
        Assert.True(containerTotal <= helmMax - Headroom, $"Helm: {containerTotal} pooled connections vs max_connections {helmMax}");

        // PgBouncer overlay: every service connection string it overrides keeps a cap.
        var overlay = File.ReadAllLines(Path.Combine(root, "docker-compose.pgbouncer.yml"))
            .Where(l => l.Contains("ConnectionStrings__Database:", StringComparison.Ordinal))
            .ToList();
        Assert.NotEmpty(overlay);
        Assert.All(overlay, l => Assert.Contains("Maximum Pool Size=", l));
    }

    private static List<string> ServiceSettings(string root, string file) =>
        Directory.GetDirectories(Path.Combine(root, "src", "Services"))
            .Select(service => Path.Combine(service, "Api", file))
            .Concat(Directory.GetDirectories(Path.Combine(root, "src", "Workers")).Select(worker => Path.Combine(worker, file)))
            .Where(File.Exists)
            .Where(path => DatabaseConnectionString(path).Length > 0)
            .OrderBy(path => path, StringComparer.Ordinal)
            .ToList();

    private static string DatabaseConnectionString(string path)
    {
        using var json = JsonDocument.Parse(File.ReadAllText(path), new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip });
        return json.RootElement.TryGetProperty("ConnectionStrings", out var strings)
               && strings.TryGetProperty("Database", out var database)
            ? database.GetString() ?? ""
            : "";
    }

    /// <summary>The service databases (infra/postgres/init-databases.sql) — one pool each.</summary>
    private static List<string> ServiceDatabases(string root) =>
        Regex.Matches(File.ReadAllText(Path.Combine(root, "infra", "postgres", "init-databases.sql")), @"CREATE DATABASE (\w+_db)")
            .Select(m => m.Groups[1].Value)
            .Distinct()
            .ToList();

    private static int MaxConnections(string root, string composeFile) =>
        int.Parse(Regex.Match(File.ReadAllText(Path.Combine(root, composeFile)), @"""max_connections=(\d+)""").Groups[1].Value);

    private static string RepositoryRoot()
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
