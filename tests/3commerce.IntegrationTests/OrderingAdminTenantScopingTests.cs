using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.Ordering.Domain;
using ThreeCommerce.Ordering.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Audit D3 (ADR-0093): Ordering's admin order surface acts only for the caller's tenant. A tenant-B admin (not platform
/// staff) does not see tenant A's orders in the list, gets <c>404</c> on one by id (detail and cancel — and the order is
/// not cancelled), and <c>403 tenant_forbidden</c> when it names tenant A (orders, coupon usage). Platform staff — the
/// gateway-minted <c>platform_admin</c> claim — acting for tenant A see and cancel A's order.
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase3Collection.Name)]
public sealed class OrderingAdminTenantScopingTests(Phase3Fixture fixture)
{
    private sealed record SummaryDto(Guid Id, string Status);

    [Fact]
    public async Task A_tenant_b_admin_cannot_see_or_cancel_tenant_a_orders_but_platform_staff_can()
    {
        var tenantA = Guid.CreateVersion7();
        var tenantB = Guid.CreateVersion7();
        var orderA = await SeedOrderAsync(tenantA);
        var orderB = await SeedOrderAsync(tenantB);

        using (var b = Client(tenantB))
        {
            var list = (await b.GetFromJsonAsync<List<SummaryDto>>("/admin/orders"))!;
            Assert.Contains(list, o => o.Id == orderB);
            Assert.DoesNotContain(list, o => o.Id == orderA);
            Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync($"/admin/orders/{orderA}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await b.PostAsJsonAsync($"/admin/orders/{orderA}/cancel", new { reason = "not mine" })).StatusCode);
            await AssertTenantForbiddenAsync(await b.GetAsync($"/admin/orders?tenantId={tenantA}"));
            await AssertTenantForbiddenAsync(await b.GetAsync($"/admin/promotion-redemptions?tenantId={tenantA}"));
            Assert.Equal(HttpStatusCode.OK, (await b.GetAsync("/admin/promotion-redemptions")).StatusCode);
        }

        using (var scope = fixture.Ordering.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
            Assert.Equal(OrderStatus.AwaitingPayment, (await db.Orders.AsNoTracking().SingleAsync(o => o.Id == orderA)).Status);
        }

        // Platform staff whose own tenant is the host default, acting for tenant A.
        using var platform = Client(new Guid("00000000-0000-0000-0000-000000000001"), platformAdmin: true);
        Assert.Contains((await platform.GetFromJsonAsync<List<SummaryDto>>($"/admin/orders?tenantId={tenantA}"))!, o => o.Id == orderA);
        Assert.Equal(HttpStatusCode.OK, (await platform.GetAsync($"/admin/orders/{orderA}")).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await platform.PostAsJsonAsync($"/admin/orders/{orderA}/cancel", new { reason = "staff" })).StatusCode);
    }

    private HttpClient Client(Guid tenant, bool platformAdmin = false)
    {
        var client = fixture.Ordering.CreateClient();
        client.DefaultRequestHeaders.Add(InternalClaimsAuth.HeaderName,
            fixture.MintInternalClaims(Guid.CreateVersion7(), "admin", tenantId: tenant, platformAdmin: platformAdmin));
        return client;
    }

    // An unpaid order (cancellable) of the tenant.
    private async Task<Guid> SeedOrderAsync(Guid tenant)
    {
        var id = Guid.CreateVersion7();
        using var scope = fixture.Ordering.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        db.Orders.Add(new Order
        {
            Id = id,
            TenantId = tenant,
            Email = $"scoped-{id:N}@example.com",
            Status = OrderStatus.AwaitingPayment,
            NetMinor = 1000,
            TaxMinor = 0,
            GrossMinor = 1000,
            Currency = "EUR",
            ShipName = "Scoped",
            ShipLine1 = "1 St",
            ShipCity = "Berlin",
            ShipPostcode = "10115",
            ShipCountry = "DE",
            CreatedAt = DateTimeOffset.UtcNow,
            Lines =
            [
                new OrderLine
                {
                    Id = Guid.CreateVersion7(),
                    OrderId = id,
                    ProductId = Guid.CreateVersion7(),
                    Title = "Scoped widget",
                    UnitPriceMinor = 1000,
                    Quantity = 1,
                    SupplierId = Guid.CreateVersion7(),
                },
            ],
        });
        await db.SaveChangesAsync();
        return id;
    }

    private static async Task AssertTenantForbiddenAsync(HttpResponseMessage response)
    {
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"expected 403, got {(int)response.StatusCode}: {raw}");
        Assert.Equal(AdminTenant.ForbiddenErrorCode, JsonDocument.Parse(raw).RootElement.GetProperty("errorCode").GetString());
    }
}
