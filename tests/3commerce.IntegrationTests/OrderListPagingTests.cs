using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Web;
using ThreeCommerce.Ordering.Domain;
using ThreeCommerce.Ordering.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Audit E12 (ADR-0097): the order lists page by keyset cursor, and the lookups behind them are indexed.
/// Paging returns every row exactly once across pages (rows sharing a CreatedAt included), under the caller's own
/// tenant/owner binding (a cursor minted for tenant A reads nothing of A's from tenant B); the customer order list,
/// the admin list and the guest-order attach each use their index (EXPLAIN on the real Postgres).
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase3Collection.Name)]
public sealed class OrderListPagingTests(Phase3Fixture fixture)
{
    private sealed record SummaryDto(Guid Id, string Status);

    [Fact]
    public async Task The_admin_list_pages_every_order_exactly_once_and_stays_bound_to_the_tenant()
    {
        var tenantA = Guid.CreateVersion7();
        var tenantB = Guid.CreateVersion7();
        var sameInstant = DateTimeOffset.UtcNow.AddMinutes(-5);
        var a = new List<Guid>();
        for (var i = 0; i < 7; i++)
        {
            // Three share one CreatedAt: the id tie-break must keep them from being skipped or repeated.
            a.Add(await SeedOrderAsync(tenantA, null, i < 3 ? sameInstant : sameInstant.AddSeconds(i), $"a{i}@example.com"));
        }

        var b = new List<Guid> { await SeedOrderAsync(tenantB, null, sameInstant, "b0@example.com"), await SeedOrderAsync(tenantB, null, sameInstant, "b1@example.com") };

        using var adminA = Client(tenantA, "admin");
        var (seen, pages, firstCursor) = await WalkAsync(adminA, "/admin/orders", limit: 3);
        Assert.Equal(3, pages);
        Assert.Equal(a.OrderBy(x => x), seen.OrderBy(x => x)); // each exactly once, nothing of tenant B
        Assert.Equal(seen.Count, seen.Distinct().Count());

        // A cursor minted for tenant A, replayed by tenant B: the tenant filter still applies, so only B's rows come back.
        using var adminB = Client(tenantB, "admin");
        var replay = await adminB.GetAsync($"/admin/orders?limit=50&cursor={Uri.EscapeDataString(firstCursor!)}");
        replay.EnsureSuccessStatusCode();
        var replayed = (await replay.Content.ReadFromJsonAsync<List<SummaryDto>>())!.Select(o => o.Id).ToList();
        Assert.All(replayed, id => Assert.Contains(id, b));
        Assert.DoesNotContain(replayed, id => a.Contains(id));

        // A malformed cursor is a 400, not a 500; an oversized limit is clamped (not an error).
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, (await adminA.GetAsync("/admin/orders?cursor=not-a-cursor")).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.OK, (await adminA.GetAsync("/admin/orders?limit=100000")).StatusCode);
    }

    [Fact]
    public async Task The_customer_order_list_pages_only_the_callers_own_orders()
    {
        var tenant = Guid.CreateVersion7();
        var me = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        var mine = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            mine.Add(await SeedOrderAsync(tenant, me, DateTimeOffset.UtcNow.AddMinutes(-i), $"me{i}@example.com"));
        }

        await SeedOrderAsync(tenant, other, DateTimeOffset.UtcNow, "other@example.com");

        using var client = Client(tenant, "customer", me);
        var (seen, pages, _) = await WalkAsync(client, "/orders", limit: 2);
        Assert.Equal(3, pages);
        Assert.Equal(mine, seen); // newest first, each exactly once, none of the other customer's
    }

    [Fact]
    public async Task The_order_lookups_use_their_indexes()
    {
        using var scope = fixture.Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        var uid = Guid.CreateVersion7();
        var tenant = Guid.CreateVersion7();

        // The exact shapes the endpoints/consumer issue (constants are inlined so the statement can be EXPLAINed).
        var customerList = db.Orders.AsNoTracking().Where(o => o.UserId == uid)
            .OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Id).Take(51).ToQueryString();
        var adminList = db.Orders.AsNoTracking().Where(o => o.TenantId == tenant)
            .OrderByDescending(o => o.CreatedAt).ThenByDescending(o => o.Id).Take(201).ToQueryString();
        var guestAttach = db.Orders.AsNoTracking().Where(o => o.UserId == null && o.Email.ToLower() == "guest@example.com")
            .Select(o => o.Id).ToQueryString();

        Assert.Contains("IX_Orders_UserId_CreatedAt", await ExplainAsync(db, customerList));
        Assert.Contains("IX_Orders_TenantId_CreatedAt", await ExplainAsync(db, adminList));
        Assert.Contains("IX_Orders_GuestEmailLower", await ExplainAsync(db, guestAttach));
    }

    // The planner may prefer a seq scan on a near-empty table; forbidding it proves the index is USABLE for the shape.
    private static async Task<string> ExplainAsync(OrderingDbContext db, string sql)
    {
        var connection = db.Database.GetDbConnection();
        await connection.OpenAsync();
        try
        {
            await using (var set = connection.CreateCommand())
            {
                set.CommandText = "SET enable_seqscan = off";
                await set.ExecuteNonQueryAsync();
            }

            await using var cmd = connection.CreateCommand();
            cmd.CommandText = "EXPLAIN " + Inline(sql);
            var plan = new System.Text.StringBuilder();
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                plan.AppendLine(reader.GetString(0));
            }

            return plan.ToString();
        }
        finally
        {
            await using var reset = connection.CreateCommand();
            reset.CommandText = "RESET enable_seqscan";
            await reset.ExecuteNonQueryAsync();
            await connection.CloseAsync();
        }
    }

    // ToQueryString renders parameters as "-- @name='value'" comment lines; inline them so the statement can be EXPLAINed.
    private static string Inline(string sql)
    {
        var body = new System.Text.StringBuilder();
        var values = new List<(string Name, string Value)>();
        foreach (var line in sql.Split('\n'))
        {
            var m = System.Text.RegularExpressions.Regex.Match(line, @"^-- (@\w+)='(.*?)'");
            if (m.Success)
            {
                values.Add((m.Groups[1].Value, m.Groups[2].Value));
            }
            else if (!line.StartsWith("--", StringComparison.Ordinal))
            {
                body.AppendLine(line);
            }
        }

        var text = body.ToString();
        foreach (var (name, value) in values.OrderByDescending(v => v.Name.Length))
        {
            text = text.Replace(name, $"'{value}'", StringComparison.Ordinal);
        }

        return text;
    }

    private static async Task<(List<Guid> Ids, int Pages, string? FirstCursor)> WalkAsync(HttpClient client, string path, int limit)
    {
        var ids = new List<Guid>();
        string? cursor = null;
        string? first = null;
        var pages = 0;
        do
        {
            var response = await client.GetAsync($"{path}?limit={limit}" + (cursor is null ? "" : $"&cursor={Uri.EscapeDataString(cursor)}"));
            response.EnsureSuccessStatusCode();
            ids.AddRange((await response.Content.ReadFromJsonAsync<List<SummaryDto>>())!.Select(o => o.Id));
            cursor = response.Headers.TryGetValues(KeysetPaging.NextCursorHeader, out var values) ? values.Single() : null;
            first ??= cursor;
            pages++;
            Assert.True(pages < 20, "paging did not terminate");
        }
        while (cursor is not null);

        return (ids, pages, first);
    }

    private HttpClient Client(Guid tenant, string role, Guid? user = null)
    {
        var client = fixture.Ordering.CreateClient();
        client.DefaultRequestHeaders.Add(InternalClaimsAuth.HeaderName,
            fixture.MintInternalClaims(user ?? Guid.CreateVersion7(), role, tenantId: tenant));
        return client;
    }

    private async Task<Guid> SeedOrderAsync(Guid tenant, Guid? userId, DateTimeOffset createdAt, string email)
    {
        var id = Guid.CreateVersion7();
        using var scope = fixture.Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        db.Orders.Add(new Order
        {
            Id = id,
            TenantId = tenant,
            UserId = userId,
            Email = email,
            Status = OrderStatus.AwaitingPayment,
            NetMinor = 1000,
            TaxMinor = 0,
            GrossMinor = 1000,
            Currency = "EUR",
            ShipName = "Paged",
            ShipLine1 = "1 St",
            ShipCity = "Berlin",
            ShipPostcode = "10115",
            ShipCountry = "DE",
            CreatedAt = createdAt,
            Lines =
            [
                new OrderLine { Id = Guid.CreateVersion7(), OrderId = id, ProductId = Guid.CreateVersion7(), Title = "Paged widget", UnitPriceMinor = 1000, Quantity = 1, SupplierId = Guid.CreateVersion7() },
            ],
        });
        await db.SaveChangesAsync();
        return id;
    }
}
