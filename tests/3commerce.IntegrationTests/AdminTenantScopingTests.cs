using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.Catalog.Domain;
using ThreeCommerce.Catalog.Infrastructure;
using ThreeCommerce.Identity.Domain.Authz;
using ThreeCommerce.Identity.Infrastructure;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Infrastructure;
using ThreeCommerce.Support.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Audit D3 (ADR-0093): the admin surfaces of Catalog, Identity RBAC, Support RMAs and the services bound by
/// <see cref="AdminTenant.BindAdminTenant{TBuilder}"/> act only inside a tenant the caller may act for. A NON-platform
/// tenant admin of tenant B (a real Identity membership + the built-in admin role in B, decided by the in-process PDP) gets
/// a <c>404</c> on tenant A's rows by id and a <c>403 tenant_forbidden</c> when it names tenant A. Platform staff — the
/// <c>platform_admin</c> claim the gateway mints from <c>Principal.IsPlatformAdmin</c> — acting for tenant A succeed. A role
/// is assignable only inside its own tenant, a built-in role's permissions cannot be edited, and an RMA refund names its
/// order's tenant on <c>RefundRequested.TenantId</c>.
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase4Collection.Name)]
public class AdminTenantScopingTests(Phase4Fixture fixture)
{
    private sealed record IdDto(Guid Id);
    private sealed record RoleDto(Guid Id, Guid? TenantId, string Key, bool IsBuiltIn);
    private sealed record RmaDto(Guid Id, Guid OrderId, string State);

    /// <summary>Tenant A's rows: a product, a storefront, its Identity roles (a built-in admin role and a custom one) and a
    /// staff membership, and an order (Support snapshot) with a Requested RMA.</summary>
    private sealed record TenantA(
        Guid Tenant, Guid AdminUser, Guid ProductId, Guid StorefrontId, Guid BuiltInRole, Guid CustomRole, Guid Membership,
        Guid OrderId, Guid RmaId);

    [Fact]
    public async Task A_tenant_b_admin_cannot_reach_tenant_a_catalog_rbac_rmas_or_bound_services()
    {
        var a = await SeedTenantAAsync();
        var tenantB = Guid.CreateVersion7();
        var adminB = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "admin", tenantId: tenantB);

        // Catalog: tenant A's product and storefront by id are "not found"; naming tenant A is refused; the import (which
        // writes into the host default tenant) is refused.
        using (var catalog = Client(fixture.Catalog.CreateClient(), adminB, tenantB))
        {
            Assert.Equal(HttpStatusCode.NotFound, (await catalog.GetAsync($"/admin/products/{a.ProductId}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await catalog.DeleteAsync($"/admin/products/{a.ProductId}")).StatusCode);
            Assert.DoesNotContain((await catalog.GetFromJsonAsync<List<IdDto>>("/admin/products?pageSize=200"))!, p => p.Id == a.ProductId);
            await AssertTenantForbiddenAsync(await catalog.GetAsync($"/admin/products?tenantId={a.Tenant}"));
            await AssertTenantForbiddenAsync(await catalog.GetAsync($"/admin/storefronts?tenantId={a.Tenant}"));
            await AssertTenantForbiddenAsync(await catalog.GetAsync($"/admin/settings?tenantId={a.Tenant}"));
            await AssertTenantForbiddenAsync(await catalog.GetAsync($"/admin/offers?tenantId={a.Tenant}"));
            await AssertTenantForbiddenAsync(await catalog.GetAsync($"/admin/promotions?tenantId={a.Tenant}"));
            Assert.Equal(HttpStatusCode.NotFound, (await catalog.GetAsync($"/admin/storefronts/{a.StorefrontId}/readiness")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await catalog.PostAsync($"/admin/storefronts/{a.StorefrontId}/pause", null)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await catalog.GetAsync($"/admin/storefronts/{a.StorefrontId}/products")).StatusCode);
            await AssertTenantForbiddenAsync(await catalog.PostAsJsonAsync("/admin/storefronts",
                new { tenantId = a.Tenant, name = "Planted", visibility = 0 }));
            await AssertTenantForbiddenAsync(await catalog.PostAsync("/admin/import-runs", null));
        }

        // Identity RBAC: naming tenant A is refused; A's roles and memberships by id are "not found".
        using (var identity = Client(fixture.Identity.CreateClient(), adminB, tenantB))
        {
            await AssertTenantForbiddenAsync(await identity.GetAsync($"/admin/rbac/roles?tenantId={a.Tenant}"));
            var own = (await identity.GetFromJsonAsync<List<RoleDto>>("/admin/rbac/roles"))!;
            Assert.NotEmpty(own);
            Assert.All(own, r => Assert.Equal(tenantB, r.TenantId));
            await AssertTenantForbiddenAsync(await identity.PostAsJsonAsync("/admin/rbac/roles",
                new { tenantId = a.Tenant, key = "planted", name = "Planted", permissionKeys = new[] { "order.view" } }));
            Assert.Equal(HttpStatusCode.NotFound, (await identity.PutAsJsonAsync($"/admin/rbac/roles/{a.CustomRole}/permissions",
                new { permissionKeys = new[] { "payment.refund" } })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await identity.DeleteAsync($"/admin/rbac/roles/{a.CustomRole}")).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await identity.PostAsync($"/admin/rbac/memberships/{a.Membership}/roles/{a.CustomRole}", null)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await identity.DeleteAsync($"/admin/rbac/memberships/{a.Membership}/roles/{a.BuiltInRole}")).StatusCode);
            var membershipB = await MembershipOfAsync(adminB, tenantB);
            Assert.Equal(HttpStatusCode.NotFound, (await identity.PostAsync($"/admin/rbac/memberships/{membershipB}/roles/{a.BuiltInRole}", null)).StatusCode);
            await AssertTenantForbiddenAsync(await identity.GetAsync(
                $"/admin/rbac/principals/{Guid.CreateVersion7()}/effective-permissions?tenantId={a.Tenant}"));
        }

        // Support RMAs: A's RMA is not listed and is "not found" by id; an admin refund of A's order is "not found".
        using (var support = Client(fixture.Support.CreateClient(), adminB, tenantB))
        {
            Assert.DoesNotContain((await support.GetFromJsonAsync<List<RmaDto>>("/admin/rmas"))!, r => r.Id == a.RmaId);
            await AssertTenantForbiddenAsync(await support.GetAsync($"/admin/rmas?tenantId={a.Tenant}"));
            Assert.Equal(HttpStatusCode.NotFound, (await support.PostAsync($"/admin/rmas/{a.RmaId}/deny", null)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound,
                (await support.PostAsJsonAsync($"/admin/rmas/{a.RmaId}/approve", new { requireReturn = false })).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound,
                (await support.PostAsJsonAsync("/admin/rmas", new { orderId = a.OrderId, reason = "not mine" })).StatusCode);
        }

        // Services bound declaratively (BindAdminTenant): naming tenant A is refused before the handler runs.
        using (var fulfillment = Client(fixture.Fulfillment.CreateClient(), adminB, tenantB))
        {
            await AssertTenantForbiddenAsync(await fulfillment.GetAsync($"/admin/inventory/locations?tenantId={a.Tenant}"));
            await AssertTenantForbiddenAsync(await fulfillment.PostAsJsonAsync("/admin/inventory/locations",
                new { tenantId = a.Tenant, entityId = Guid.CreateVersion7(), name = "Planted", kind = 1 }));
            Assert.Equal(HttpStatusCode.OK, (await fulfillment.GetAsync("/admin/inventory/locations")).StatusCode);
        }

        using (var audit = Client(fixture.Audit.CreateClient(), adminB, tenantB))
        {
            await AssertTenantForbiddenAsync(await audit.GetAsync($"/admin/audit?tenantId={a.Tenant}"));
        }

        using (var marketing = Client(fixture.Marketing.CreateClient(), adminB, tenantB))
        {
            await AssertTenantForbiddenAsync(await marketing.GetAsync($"/admin/campaigns?tenantId={a.Tenant}"));
        }

        // Nothing of A's moved.
        await WaitForRmaStateAsync(a.RmaId, "Requested");
        using var scope = fixture.Catalog.Services.CreateScope();
        Assert.True(await scope.ServiceProvider.GetRequiredService<CatalogDbContext>().Products.AnyAsync(p => p.Id == a.ProductId));
    }

    [Fact]
    public async Task Platform_staff_act_for_tenant_a_and_a_tenant_admin_without_the_permission_is_refused()
    {
        var a = await SeedTenantAAsync();
        var staff = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "admin", platformAdmin: true);
        var home = PdpTestSupport.DefaultTenant;

        using (var catalog = Client(fixture.Catalog.CreateClient(), staff, home, platformAdmin: true))
        {
            Assert.Contains((await catalog.GetFromJsonAsync<List<IdDto>>($"/admin/products?tenantId={a.Tenant}&pageSize=200"))!, p => p.Id == a.ProductId);
            Assert.Equal(HttpStatusCode.OK, (await catalog.GetAsync($"/admin/products/{a.ProductId}")).StatusCode);
            Assert.Contains((await catalog.GetFromJsonAsync<List<IdDto>>($"/admin/storefronts?tenantId={a.Tenant}"))!, s => s.Id == a.StorefrontId);
        }

        using (var identity = Client(fixture.Identity.CreateClient(), staff, home, platformAdmin: true))
        {
            Assert.Contains((await identity.GetFromJsonAsync<List<RoleDto>>($"/admin/rbac/roles?tenantId={a.Tenant}"))!, r => r.Id == a.CustomRole);
        }

        using (var support = Client(fixture.Support.CreateClient(), staff, home, platformAdmin: true))
        {
            Assert.Contains((await support.GetFromJsonAsync<List<RmaDto>>($"/admin/rmas?tenantId={a.Tenant}"))!, r => r.Id == a.RmaId);
        }

        using (var fulfillment = Client(fixture.Fulfillment.CreateClient(), staff, home, platformAdmin: true))
        {
            Assert.Equal(HttpStatusCode.OK, (await fulfillment.GetAsync($"/admin/inventory/locations?tenantId={a.Tenant}")).StatusCode);
        }

        // The admin ROLE claim alone is not enough for RBAC: a tenant-A member with the Ops role (no rbac.role.*) is refused.
        var ops = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "ops", tenantId: a.Tenant);
        using var opsClient = Client(fixture.Identity.CreateClient(), ops, a.Tenant);
        var refused = await opsClient.GetAsync("/admin/rbac/roles");
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("permission_denied", await ErrorCodeAsync(refused));
    }

    [Fact]
    public async Task A_role_is_assigned_only_within_its_tenant_and_a_built_in_roles_permissions_cannot_be_edited()
    {
        var a = await SeedTenantAAsync();
        var tenantB = Guid.CreateVersion7();
        var memberB = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "support", tenantId: tenantB);
        var membershipB = await MembershipOfAsync(memberB, tenantB);
        var staff = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "admin", platformAdmin: true);

        // Platform staff may act for both tenants, yet tenant A's role never lands on a tenant-B membership.
        using var platform = Client(fixture.Identity.CreateClient(), staff, PdpTestSupport.DefaultTenant, platformAdmin: true);
        var mismatch = await platform.PostAsync($"/admin/rbac/memberships/{membershipB}/roles/{a.CustomRole}", null);
        Assert.Equal(HttpStatusCode.Conflict, mismatch.StatusCode);
        Assert.Equal("role_tenant_mismatch", await ErrorCodeAsync(mismatch));

        // A built-in role's permissions are code-defined: refused for platform staff and for the tenant's own admin.
        using var ownAdmin = Client(fixture.Identity.CreateClient(), a.AdminUser, a.Tenant);
        foreach (var client in new[] { platform, ownAdmin })
        {
            var locked = await client.PutAsJsonAsync($"/admin/rbac/roles/{a.BuiltInRole}/permissions", new { permissionKeys = new[] { "order.view" } });
            Assert.Equal(HttpStatusCode.Conflict, locked.StatusCode);
            Assert.Equal("role_locked", await ErrorCodeAsync(locked));
        }

        // The tenant's own admin edits its custom role and assigns it inside its tenant.
        Assert.Equal(HttpStatusCode.OK, (await ownAdmin.PutAsJsonAsync($"/admin/rbac/roles/{a.CustomRole}/permissions",
            new { permissionKeys = new[] { "order.view", "order.manage" } })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ownAdmin.PostAsync($"/admin/rbac/memberships/{a.Membership}/roles/{a.CustomRole}", null)).StatusCode);

        using var scope = fixture.Identity.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        Assert.False(await db.MembershipRoles.AnyAsync(mr => mr.TenantMembershipId == membershipB && mr.RoleId == a.CustomRole));
        Assert.True(await db.MembershipRoles.AnyAsync(mr => mr.TenantMembershipId == a.Membership && mr.RoleId == a.CustomRole));
        var builtInKeys = await db.RolePermissions.Where(rp => rp.RoleId == a.BuiltInRole).Select(rp => rp.PermissionKey).ToListAsync();
        Assert.Contains("payment.refund", builtInKeys); // untouched: the admin template, not ["order.view"]
    }

    [Fact]
    public async Task An_rma_refund_names_its_orders_tenant()
    {
        var tenantA = Guid.CreateVersion7();
        var adminA = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "admin", tenantId: tenantA);
        using var support = Client(fixture.Support.CreateClient(), adminA, tenantA);

        // Tenant A's order, paid in tenant A: tenant A's admin refunds it, and the refund is executed under tenant A.
        var paid = Guid.CreateVersion7();
        await SeedSnapshotAsync(paid, tenantA, 4_000);
        await fixture.SeedSucceededPaymentAsync(paid, grossMinor: 4_000, taxMinor: 0, tenantId: tenantA);
        var refund = await support.PostAsJsonAsync("/admin/rmas", new { orderId = paid, reason = "tenant-bound refund" });
        Assert.Equal(HttpStatusCode.Accepted, refund.StatusCode);
        var rmaId = (await refund.Content.ReadFromJsonAsync<RmaDto>())!.Id;
        await WaitForRmaStateAsync(rmaId, "RefundIssued");
        using (var scope = fixture.Payments.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            Assert.True(await db.Refunds.AnyAsync(r => r.OrderId == paid && r.TenantId == tenantA));
        }

        // The binding itself: an order Support knows as tenant A's whose only payment (by order id) is another tenant's.
        // RefundRequested.TenantId = A, so Payments refunds nothing — before D3 the request carried no tenant and the other
        // tenant's payment would have been refunded.
        var crossed = Guid.CreateVersion7();
        var other = Guid.CreateVersion7();
        await SeedSnapshotAsync(crossed, tenantA, 3_000);
        await fixture.SeedSucceededPaymentAsync(crossed, grossMinor: 3_000, taxMinor: 0, tenantId: other);
        var blocked = await support.PostAsJsonAsync("/admin/rmas", new { orderId = crossed, reason = "crossed tenants" });
        Assert.Equal(HttpStatusCode.Accepted, blocked.StatusCode);
        await WaitForRmaStateAsync((await blocked.Content.ReadFromJsonAsync<RmaDto>())!.Id, "RefundFailed");
        using (var scope = fixture.Payments.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            Assert.False(await db.Refunds.AnyAsync(r => r.OrderId == crossed));
            Assert.Equal(PaymentStatus.Succeeded, (await db.Payments.SingleAsync(p => p.OrderId == crossed)).Status);
        }
    }

    private async Task<TenantA> SeedTenantAAsync()
    {
        var tenant = Guid.CreateVersion7();
        var adminA = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "admin", tenantId: tenant);

        // Identity: the built-in admin role of A, a custom role of A, and A's admin membership.
        Guid builtIn, custom, membership;
        using (var scope = fixture.Identity.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
            builtIn = await db.Roles.Where(r => r.TenantId == tenant && r.Key == "admin").Select(r => r.Id).SingleAsync();
            custom = Guid.CreateVersion7();
            db.Roles.Add(new Role { Id = custom, TenantId = tenant, Key = $"custom-{custom:N}"[..20], Name = "Custom", CreatedAt = DateTimeOffset.UtcNow });
            await db.SaveChangesAsync();
            membership = await MembershipOfAsync(adminA, tenant);
        }

        // Catalog: a product and a storefront of A.
        var productId = Guid.CreateVersion7();
        Guid storefrontId;
        using (var scope = fixture.Catalog.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
            db.Products.Add(new Product
            {
                Id = productId,
                TenantId = tenant,
                CategoryId = Guid.CreateVersion7(),
                Slug = $"scoped-{productId:N}",
                Title = "Tenant A widget",
                Brand = "Acme",
            });
            var storefront = Storefront.Create(tenant, $"Tenant A store {productId:N}", DateTimeOffset.UtcNow);
            db.Storefronts.Add(storefront);
            await db.SaveChangesAsync();
            storefrontId = storefront.Id;
        }

        // Support: A's order and a Requested RMA on it, opened by A's own admin.
        var orderId = Guid.CreateVersion7();
        await SeedSnapshotAsync(orderId, tenant, 2_500);
        using var support = Client(fixture.Support.CreateClient(), adminA, tenant);
        var opened = await support.PostAsJsonAsync("/admin/rmas", new { orderId, reason = "return", autoApprove = false });
        Assert.Equal(HttpStatusCode.Accepted, opened.StatusCode);
        var rmaId = (await opened.Content.ReadFromJsonAsync<RmaDto>())!.Id;
        await WaitForRmaStateAsync(rmaId, "Requested");

        return new TenantA(tenant, adminA, productId, storefrontId, builtIn, custom, membership, orderId, rmaId);
    }

    private async Task SeedSnapshotAsync(Guid orderId, Guid tenant, long grossMinor)
    {
        await fixture.SeedOwnedOrderSnapshotAsync(orderId, fixture.CustomerUserId, grossMinor);
        using var scope = fixture.Support.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SupportDbContext>();
        var snapshot = await db.OrderSnapshots.SingleAsync(o => o.OrderId == orderId);
        snapshot.TenantId = tenant;
        await db.SaveChangesAsync();
    }

    private async Task<Guid> MembershipOfAsync(Guid userId, Guid tenant)
    {
        using var scope = fixture.Identity.Services.CreateScope();
        var pdp = scope.ServiceProvider.GetRequiredService<PolicyDecisionService>();
        var principal = await pdp.ResolvePrincipalForUserAsync(userId, tenant, default);
        var db = scope.ServiceProvider.GetRequiredService<IdentityDbContext>();
        return await db.TenantMemberships.Where(m => m.PrincipalId == principal && m.TenantId == tenant).Select(m => m.Id).SingleAsync();
    }

    private HttpClient Client(HttpClient client, Guid userId, Guid tenant, bool platformAdmin = false)
    {
        client.DefaultRequestHeaders.Add(InternalClaimsAuth.HeaderName,
            fixture.MintInternalClaims(userId, "admin", tenantId: tenant.ToString(), platformAdmin: platformAdmin));
        return client;
    }

    private async Task WaitForRmaStateAsync(Guid rmaId, string expected)
    {
        string? last = null;
        await Eventually.UntilAsync(
            async () =>
            {
                using var scope = fixture.Support.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<SupportDbContext>();
                last = (await db.Rmas.AsNoTracking().FirstOrDefaultAsync(r => r.CorrelationId == rmaId))?.CurrentState;
                return last == expected;
            },
            () => new TimeoutException($"RMA {rmaId} did not reach {expected} (last: {last ?? "none"})."),
            interval: TimeSpan.FromMilliseconds(300));
    }

    private static async Task<string?> ErrorCodeAsync(HttpResponseMessage response)
    {
        var raw = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(raw).RootElement.TryGetProperty("errorCode", out var code) ? code.GetString() : null;
    }

    private static async Task AssertTenantForbiddenAsync(HttpResponseMessage response)
    {
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"expected 403, got {(int)response.StatusCode}: {raw}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(AdminTenant.ForbiddenErrorCode, JsonDocument.Parse(raw).RootElement.GetProperty("errorCode").GetString());
    }
}
