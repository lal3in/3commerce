using System.Text.RegularExpressions;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Unit-lane guard (audit E5, ADR-0098): AGENTS.md says every admin mutation records an audit entry in the same unit of work.
/// This scans the service endpoint sources for POST/PUT/PATCH/DELETE routes of an admin group (a <c>MapGroup</c> that names
/// <c>AdminPolicy</c> or a <c>/admin</c> path, or a direct <c>/admin</c> route) and requires the route's handler to reference
/// the audit recorder. A route that is audited somewhere other than its handler, or is not a business mutation at all, is
/// listed below WITH its reason — adding an unaudited admin mutation without one fails the build.
/// </summary>
public sealed class AdminMutationAuditGuardTests
{
    /// <summary>Admin mutation routes that deliberately have no audit call in their handler (file name, handler).</summary>
    private static readonly Dictionary<string, string> Exempt = new(StringComparer.Ordinal)
    {
        ["CatalogImageEndpoints.cs:Upload"] = "writes a file to the object store only; no business row changes (the product edit that uses the URL is audited)",
        ["EntityEndpoints.cs:OpenSupplierChangeRequest"] = "audited inside SupplierChangeRequestService (same SaveChanges)",
        ["EntityEndpoints.cs:ApproveSupplierChangeRequest"] = "audited inside SupplierChangeRequestService (same SaveChanges)",
        ["EntityEndpoints.cs:RejectSupplierChangeRequest"] = "audited inside SupplierChangeRequestService (same SaveChanges)",
        ["DevAdminEndpoints.cs:Create"] = "Development-only bootstrap of the first admin (404 outside Development)",
        ["ContentEndpoints.cs:PreviewToken"] = "mints a signed read-only link; nothing is stored or changed",
    };

    private static readonly Regex Group = new(@"var\s+(?<v>\w+)\s*=\s*\w+\.MapGroup\((?<args>[^;]*);", RegexOptions.Compiled);
    private static readonly Regex Route = new(@"(?<recv>\w+)\s*\.\s*Map(?<verb>Post|Put|Delete|Patch)\((?<rest>[^;]*);", RegexOptions.Compiled);
    private static readonly Regex NamedHandler = new(@"^\s*""(?<path>[^""]*)""\s*,\s*(?<h>\w+)\s*[,)]", RegexOptions.Compiled);

    [Fact]
    public void Every_admin_mutation_endpoint_records_an_audit_entry()
    {
        var root = RepoRoot();
        var violations = new List<string>();
        var seenExempt = new HashSet<string>(StringComparer.Ordinal);
        var checkedRoutes = 0;

        var files = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(f => f.Contains($"{Path.DirectorySeparatorChar}Api{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
                        && f.Contains($"{Path.DirectorySeparatorChar}Endpoints{Path.DirectorySeparatorChar}", StringComparison.Ordinal));
        foreach (var file in files)
        {
            var source = File.ReadAllText(file);
            var name = Path.GetFileName(file);
            var adminGroups = Group.Matches(source)
                .Where(m => m.Groups["args"].Value.Contains("AdminPolicy") || m.Groups["args"].Value.Contains("\"/admin"))
                .Select(m => m.Groups["v"].Value).ToHashSet();

            foreach (Match route in Route.Matches(source))
            {
                var rest = route.Groups["rest"].Value;
                var recv = route.Groups["recv"].Value;
                var admin = adminGroups.Contains(recv)
                    || (recv is "app" or "endpoints" && (rest.Contains("AdminPolicy") || rest.Contains("\"/admin")));
                if (!admin)
                {
                    continue;
                }

                checkedRoutes++;
                var handler = NamedHandler.Match(rest);
                if (!handler.Success)
                {
                    if (!rest.Contains("udit"))
                    {
                        violations.Add($"{name}: lambda route {route.Groups["verb"].Value} {rest[..Math.Min(60, rest.Length)]} has no audit call");
                    }

                    continue;
                }

                var key = $"{name}:{handler.Groups["h"].Value}";
                var body = HandlerBody(source, handler.Groups["h"].Value);
                if (body.Contains("udit", StringComparison.Ordinal))
                {
                    continue;
                }

                if (Exempt.ContainsKey(key))
                {
                    seenExempt.Add(key);
                    continue;
                }

                violations.Add($"{key} ({route.Groups["verb"].Value} {handler.Groups["path"].Value}) records no audit entry");
            }
        }

        Assert.True(checkedRoutes > 60, $"the scan found only {checkedRoutes} admin mutation routes — the guard is not seeing the endpoints");
        Assert.True(violations.Count == 0,
            "Admin mutations must record an audit entry in the SAME unit of work (AGENTS.md; audit E5, ADR-0098). Call "
            + "audit.RecordAsync(user.Mutation(...)) before SaveChanges, or list the route in Exempt with a reason:\n  "
            + string.Join("\n  ", violations));
        var stale = Exempt.Keys.Except(seenExempt).ToList();
        Assert.True(stale.Count == 0, "Exempt entries no longer match an unaudited admin route — remove them:\n  " + string.Join("\n  ", stale));
    }

    private static string HandlerBody(string source, string handler)
    {
        var m = Regex.Match(source, @"static[^\n(]*\b" + handler + @"\s*\(");
        if (!m.Success)
        {
            return string.Empty;
        }

        // The match includes the handler's own declaration; search past it for the next member.
        var after = Regex.Match(source[(m.Index + m.Length)..], @"\n    (private|public|internal) static");
        return source.Substring(m.Index, m.Length + (after.Success ? after.Index : source.Length - m.Index - m.Length));
    }

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "3commerce.sln")))
        {
            dir = dir.Parent;
        }

        return dir?.FullName ?? throw new InvalidOperationException("repo root (3commerce.sln) not found");
    }
}
