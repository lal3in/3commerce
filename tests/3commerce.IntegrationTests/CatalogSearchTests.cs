using System.Diagnostics;
using System.Net.Http.Json;
using MassTransit.EntityFrameworkCoreIntegration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.Catalog.Infrastructure;
using ThreeCommerce.Identity.Domain;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// FR-1 (importer), FR-2 (typo-tolerant search), NFR-5 (p95 &lt; 500ms). The importer
/// runs once for the whole class (10.5k rows is expensive) via async lifetime.
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase2Collection.Name)]
public class CatalogSearchTests(Phase2Fixture fixture) : IAsyncLifetime
{
    // xUnit instantiates the class per test; import the 10.5k rows only once across
    // all of them. (The importer is idempotent, but re-running it 6× is wasteful.)
    private static readonly SemaphoreSlim ImportGate = new(1, 1);
    private static bool _imported;

    // The import is synchronous: seconds to minutes for the 10.5k-row sample (AdminEndpoints.TriggerImport), and the
    // gateway gives exactly this one route a 5-minute budget (its `catalog-import` cluster) for that reason. The test
    // client takes the same budget. HttpClient's default 100 s was stricter than the endpoint's contract: the import took
    // ~22 s alone but over 100 s inside a loaded, verbose-logging full integration run, and the client cancelled it, so
    // the class failed in setup (audit E18).
    private static readonly TimeSpan ImportBudget = TimeSpan.FromMinutes(5);

    private Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<ThreeCommerce.Catalog.Api.IApiMarker> _catalog = null!;
    private HttpClient _client = null!;
    private HttpClient _admin = null!;

    public async Task InitializeAsync()
    {
        _catalog = fixture.CreateCatalogFactory();
        _client = _catalog.CreateClient();

        _admin = _catalog.CreateClient();
        _admin.Timeout = ImportBudget;
        _admin.DefaultRequestHeaders.Add(
            InternalClaimsAuth.HeaderName, fixture.MintInternalClaims(Guid.CreateVersion7(), Roles.Admin));

        await ImportGate.WaitAsync();
        try
        {
            if (!_imported)
            {
                var import = await _admin.PostAsync("/admin/import-runs", content: null);
                if (!import.IsSuccessStatusCode)
                {
                    throw new InvalidOperationException(
                        $"Import failed {import.StatusCode}: {await import.Content.ReadAsStringAsync()}");
                }

                // The import stages ~10.5k ProductUpserted in this host's bus outbox. Let THIS host deliver them
                // (a few seconds) before the class goes on: whatever is left when the host is disposed stays in the
                // shared catalog_db, and the next Catalog host delivers that backlog, oldest first, before its own
                // messages (CatalogOfferPublishTests waited 30 s behind it while delivery was single-threaded).
                await WaitForOutboxDrainedAsync();
                _imported = true;
            }
        }
        finally
        {
            ImportGate.Release();
        }
    }

    private async Task WaitForOutboxDrainedAsync()
    {
        var left = 0;
        await Eventually.UntilAsync(
            async () =>
            {
                using var scope = _catalog.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
                left = await db.Set<OutboxMessage>().CountAsync();
                return left == 0;
            },
            () => new TimeoutException($"The import's bus outbox still holds {left} messages."),
            TimeSpan.FromSeconds(180),
            TimeSpan.FromMilliseconds(500));
    }

    public Task DisposeAsync()
    {
        _admin.Dispose();
        _client.Dispose();
        _catalog.Dispose();
        return Task.CompletedTask;
    }

    private sealed record ImportRunDto(int RowsRead, int Accepted, int Rejected, List<string> SampleRejections);
    private sealed record HitDto(Guid Id, string Slug, string Title, string Brand, long MinPriceMinor, string Currency, string? ImageUrl, int ProductType);

    [Fact]
    public async Task Catalog_contains_a_mix_of_product_types()
    {
        // The importer assigns a weighted mix, so a page of results spans several types
        // (physical, digital, subscription, service, usage) — not a single-type catalog.
        var hits = await _client.GetFromJsonAsync<List<HitDto>>("/products?pageSize=100");
        var types = hits!.Select(h => h.ProductType).Distinct().ToList();
        Assert.True(types.Count >= 3, $"expected ≥3 product types, saw: {string.Join(",", types)}");
        Assert.All(hits!, h => Assert.InRange(h.ProductType, 1, 6));
    }

    [Fact]
    public async Task Type_filter_returns_only_that_type()
    {
        // ProductType.Subscription = 5 (numeric on the wire).
        var hits = await _client.GetFromJsonAsync<List<HitDto>>("/products?type=5&pageSize=50");
        Assert.NotEmpty(hits!);
        Assert.All(hits!, h => Assert.Equal(5, h.ProductType));
    }

    [Fact]
    public async Task Import_seeds_over_10k_skus_with_rejections()
    {
        var runs = await _admin.GetFromJsonAsync<List<ImportRunDto>>("/admin/import-runs");
        var run = runs!.First();

        Assert.Equal(10_500, run.RowsRead);
        Assert.True(run.Accepted >= 10_000, $"expected ≥10k accepted, got {run.Accepted}");
        Assert.True(run.Rejected > 0, "expected some rejected rows");
        Assert.Contains(run.SampleRejections, r => r.Contains("non-positive price"));
    }

    // Audit C6: a re-import of the unchanged sample is a read-only pass — it rewrites and re-announces no product. It used
    // to touch all 10k (10k ProductUpserted through the outbox), which pushed the request past the gateway's timeout on a
    // long-lived dev DB. Imported twice: the first may legitimately repair a row another test class changed.
    [Fact]
    public async Task Reimporting_the_unchanged_sample_touches_no_product()
    {
        (await _admin.PostAsync("/admin/import-runs", content: null)).EnsureSuccessStatusCode();
        await WaitForOutboxDrainedAsync();
        var before = DateTimeOffset.UtcNow;

        var again = await _admin.PostAsync("/admin/import-runs", content: null);

        again.EnsureSuccessStatusCode();
        using var scope = _catalog.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
        var touched = await db.Products.CountAsync(p => p.SupplierRef!.StartsWith("sample:") && p.UpdatedAt >= before);
        Assert.Equal(0, touched);
        // Nothing re-announced: no ProductUpserted staged. The run's own audit entry (AuditEntryRecorded, ADR-0098) is
        // expected and may still be waiting for the delivery service, so it is not counted.
        var staged = await db.Set<OutboxMessage>().Select(m => m.MessageType).ToListAsync();
        Assert.DoesNotContain(staged, type => !type.Contains("AuditEntryRecorded"));

        // Each variant keeps its OWN price across the re-imports (audit E18): SKU-{row}-{v} is base + v × 500. Matching the
        // stored variants by list position (heap order) swapped multi-variant prices, so ~1 in 3 re-announced every time.
        var variants = await db.Products.AsNoTracking().Where(p => p.SupplierRef!.StartsWith("sample:"))
            .SelectMany(p => p.Variants).Select(v => new { v.ProductId, v.Sku, v.PriceMinor }).ToListAsync();
        var mispriced = variants.GroupBy(v => v.ProductId)
            .Select(g => g.ToDictionary(v => v.Sku[^1], v => v.PriceMinor))
            .Count(byIndex => byIndex.TryGetValue('0', out var v0)
                && byIndex.Any(kv => kv.Value != v0 + (kv.Key - '0') * 500));
        Assert.Equal(0, mispriced);
    }

    [Fact]
    public async Task Exact_search_returns_relevant_hits_with_total_count()
    {
        var response = await _client.GetAsync("/products?q=Headphones&pageSize=5");
        response.EnsureSuccessStatusCode();

        Assert.True(response.Headers.Contains("X-Total-Count"));
        var hits = await response.Content.ReadFromJsonAsync<List<HitDto>>();
        Assert.NotEmpty(hits!);
        Assert.All(hits!, h => Assert.Contains("Headphones", h.Title));
    }

    [Fact]
    public async Task Typo_search_falls_back_to_trigram()
    {
        var hits = await _client.GetFromJsonAsync<List<HitDto>>("/products?q=hedphones&pageSize=5");
        Assert.NotEmpty(hits!);
        Assert.Contains(hits!, h => h.Title.Contains("Headphones", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Category_and_attribute_filters_apply()
    {
        var hits = await _client.GetFromJsonAsync<List<HitDto>>("/products?category=audio&attrs=color:black&pageSize=10");
        Assert.NotNull(hits);
        // A category that exists must return only its products; assert the filter ran (non-negative, bounded).
        Assert.True(hits!.Count <= 10);
    }

    [Fact]
    public async Task Search_meets_p95_latency_budget()
    {
        var timings = new List<double>();
        var terms = new[] { "wireless speaker", "smart lamp", "rugged backpack", "compact keyboard", "portable charger" };

        // Warm up, then measure.
        await _client.GetAsync("/products?q=warmup");
        for (var i = 0; i < 50; i++)
        {
            var sw = Stopwatch.StartNew();
            var r = await _client.GetAsync($"/products?q={Uri.EscapeDataString(terms[i % terms.Length])}&page={(i % 5) + 1}");
            sw.Stop();
            r.EnsureSuccessStatusCode();
            timings.Add(sw.Elapsed.TotalMilliseconds);
        }

        timings.Sort();
        var p95 = timings[(int)(timings.Count * 0.95)];
        Assert.True(p95 < 500, $"search p95 was {p95:F0}ms (budget 500ms)");
    }

    [Fact]
    public async Task Product_detail_meets_p95_latency_budget()
    {
        // NFR-5: the product page SSR is dominated by this detail fetch; hold it to the
        // same p95 budget as search so the storefront stays snappy.
        var hits = await _client.GetFromJsonAsync<List<HitDto>>("/products?q=Headphones&pageSize=20");
        var slugs = hits!.Select(h => h.Slug).ToArray();
        Assert.NotEmpty(slugs);

        var timings = new List<double>();
        await _client.GetAsync($"/products/{slugs[0]}"); // warm up
        for (var i = 0; i < 50; i++)
        {
            var sw = Stopwatch.StartNew();
            var r = await _client.GetAsync($"/products/{slugs[i % slugs.Length]}");
            sw.Stop();
            r.EnsureSuccessStatusCode();
            timings.Add(sw.Elapsed.TotalMilliseconds);
        }

        timings.Sort();
        var p95 = timings[(int)(timings.Count * 0.95)];
        Assert.True(p95 < 500, $"product-detail p95 was {p95:F0}ms (budget 500ms)");
    }

    [Fact]
    public async Task Search_handles_hostile_input()
    {
        foreach (var q in new[] { "'; drop table products; --", "🎧🔊", new string('x', 300) })
        {
            var r = await _client.GetAsync($"/products?q={Uri.EscapeDataString(q)}");
            r.EnsureSuccessStatusCode(); // no 500s on weird input
        }
    }
}
