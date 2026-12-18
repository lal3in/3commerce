using System.Net;
using System.Net.Http.Json;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Audit E5 (ADR-0097): the admin mutations that used to leave no trace now record an audit entry in the SAME SaveChanges as
/// the change, published through the bus outbox and projected into the central Audit service. Each case drives the real admin
/// API as the tenant's operator and finds the one entry (acting tenant, actor, action, resource) in the Audit search. A
/// refused mutation records nothing, and no entry carries a credential.
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase4Collection.Name)]
public class AdminAuditCoverageTests(Phase4Fixture fixture)
{
    private static readonly Guid Tenant = Phase4Fixture.DefaultTenantId;

    private sealed record AuditEntryDto(Guid Id, long Sequence, DateTimeOffset OccurredAt, Guid? ActorId, string? ActorRole,
        string Action, string ResourceType, string ResourceId, string Outcome, string? Summary);

    private HttpClient Operator(HttpClient client, Guid actor)
    {
        client.DefaultRequestHeaders.Add(InternalClaimsAuth.HeaderName, fixture.MintInternalClaims(actor, "admin"));
        return client;
    }

    private async Task<List<AuditEntryDto>> EntriesAsync(string action, string? resourceId = null)
    {
        using var audit = fixture.Audit.CreateClient();
        audit.DefaultRequestHeaders.Add(InternalClaimsAuth.HeaderName,
            fixture.MintInternalClaims(Guid.CreateVersion7(), InternalClaimsAuth.MasterRole, tenantId: Tenant.ToString()));
        var url = $"/admin/audit?tenantId={Tenant}&action={action}" + (resourceId is null ? "" : $"&resourceId={Uri.EscapeDataString(resourceId)}");
        return await audit.GetFromJsonAsync<List<AuditEntryDto>>(url) ?? [];
    }

    /// <summary>Waits for the entry of one change and asserts it is the only one, under the acting tenant and actor.</summary>
    private async Task<AuditEntryDto> OneEntryAsync(string action, string resourceId, Guid actor)
    {
        List<AuditEntryDto> found = [];
        await Eventually.UntilAsync(
            async () => (found = await EntriesAsync(action, resourceId)).Count > 0,
            () => new TimeoutException($"No '{action}' audit entry for {resourceId} under tenant {Tenant}."),
            TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(250));
        var entry = Assert.Single(found);
        Assert.Equal(actor, entry.ActorId);
        Assert.Equal("Success", entry.Outcome);
        return entry;
    }

    /// <summary>A change that was refused recorded nothing: proven after a later, successful change has already arrived.</summary>
    private async Task AssertNoEntryAsync(string action, string marker)
    {
        var entries = await EntriesAsync(action);
        Assert.DoesNotContain(entries, e => (e.Summary ?? "").Contains(marker) || e.ResourceId.Contains(marker));
    }

    [Fact]
    public async Task Fulfillment_inventory_holds_and_carriers_are_audited_without_credentials()
    {
        var actor = Guid.CreateVersion7();
        using var admin = Operator(fixture.Fulfillment.CreateClient(), actor);

        var create = await admin.PostAsJsonAsync("/admin/inventory/locations",
            new { entityId = Guid.CreateVersion7(), name = $"Audit-WH-{Guid.NewGuid():N}"[..20], kind = 1 });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var location = (await create.Content.ReadFromJsonAsync<LocationDto>())!;
        await OneEntryAsync("fulfillment.inventory.location.create", location.Id.ToString(), actor);

        var productId = Guid.CreateVersion7();
        var stock = await admin.PostAsJsonAsync("/admin/inventory/stock", new { locationId = location.Id, productId, onHand = 12 });
        Assert.Equal(HttpStatusCode.OK, stock.StatusCode);
        var stockRow = (await stock.Content.ReadFromJsonAsync<StockDto>())!;
        var stockEntry = await OneEntryAsync("fulfillment.inventory.set_stock", stockRow.Id.ToString(), actor);
        Assert.Contains("0 -> 12", stockEntry.Summary);

        // A refused change (unknown location) records no audit.
        var unknownProduct = Guid.CreateVersion7();
        var refused = await admin.PostAsJsonAsync("/admin/inventory/stock", new { locationId = Guid.CreateVersion7(), productId = unknownProduct, onHand = 3 });
        Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);

        var referenceId = Guid.CreateVersion7();
        var restock = await admin.PostAsJsonAsync("/admin/inventory/restock", new
        {
            referenceId,
            items = new[] { new { productId, locationId = location.Id, quantity = 2 } },
        });
        Assert.Equal(HttpStatusCode.OK, restock.StatusCode);
        await OneEntryAsync("fulfillment.inventory.restock", referenceId.ToString(), actor);

        var orderId = Guid.CreateVersion7();
        var hold = await admin.PostAsJsonAsync($"/admin/orders/{orderId}/holds", new { reason = 5, note = "audit" });
        Assert.Equal(HttpStatusCode.Created, hold.StatusCode);
        var holdId = (await hold.Content.ReadFromJsonAsync<HoldDto>())!.Id;
        await OneEntryAsync("fulfillment.hold.place", holdId.ToString(), actor);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/admin/holds/{holdId}/release", null)).StatusCode);
        await OneEntryAsync("fulfillment.hold.release", holdId.ToString(), actor);

        // Carrier: configure + replace the credential reference. The reference is never copied into the entry.
        const string credentialRef = "vault://carrier/secret-ref-123";
        var carrier = await admin.PostAsJsonAsync("/admin/carriers",
            new { storefrontId = Guid.CreateVersion7(), carrier = 1, credentialRef });
        Assert.Equal(HttpStatusCode.Created, carrier.StatusCode);
        var carrierId = (await carrier.Content.ReadFromJsonAsync<CarrierDto>())!.Id;
        var configured = await OneEntryAsync("fulfillment.carrier.configure", carrierId.ToString(), actor);
        Assert.DoesNotContain("secret-ref", configured.Summary);
        Assert.Equal(HttpStatusCode.OK,
            (await admin.PutAsJsonAsync($"/admin/carriers/{carrierId}/credential", new { credentialRef = "vault://carrier/rotated-ref-456" })).StatusCode);
        var rotated = await OneEntryAsync("fulfillment.carrier.set_credential", carrierId.ToString(), actor);
        Assert.DoesNotContain("rotated-ref", rotated.Summary);
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync($"/admin/carriers/{carrierId}/activate", null)).StatusCode);
        await OneEntryAsync("fulfillment.carrier.activate", carrierId.ToString(), actor);

        await AssertNoEntryAsync("fulfillment.inventory.set_stock", unknownProduct.ToString());
    }

    [Fact]
    public async Task Usage_marketing_and_billing_schedule_changes_are_audited()
    {
        var actor = Guid.CreateVersion7();

        using (var usage = Operator(fixture.Usage.CreateClient(), actor))
        {
            var email = $"audit-{Guid.NewGuid():N}@example.test";
            var provision = await usage.PostAsJsonAsync("/admin/usage/provision", new
            {
                customerEmail = email,
                meter = 1,
                includedQuantity = 100,
                overageAllowed = false,
                overageUnitPriceMinor = 0,
                currency = "USD",
            });
            Assert.Equal(HttpStatusCode.OK, provision.StatusCode);
            var balanceId = (await provision.Content.ReadFromJsonAsync<BalanceDto>())!.Id;
            await OneEntryAsync("usage.balance.provision", balanceId.ToString(), actor);

            var record = await usage.PostAsJsonAsync("/admin/usage/record",
                new { customerEmail = email, meter = 1, quantity = 5, referenceId = $"ref-{Guid.NewGuid():N}" });
            Assert.Equal(HttpStatusCode.OK, record.StatusCode);
            var recorded = await OneEntryAsync("usage.record", balanceId.ToString(), actor);
            Assert.Contains("+5", recorded.Summary);

            // An allowance-exceeding record is refused (400) and leaves no second entry.
            var refused = await usage.PostAsJsonAsync("/admin/usage/record", new { customerEmail = email, meter = 1, quantity = 1000 });
            Assert.Equal(HttpStatusCode.BadRequest, refused.StatusCode);
            Assert.Single(await EntriesAsync("usage.record", balanceId.ToString()));
        }

        using (var marketing = Operator(fixture.Marketing.CreateClient(), actor))
        {
            var cid = $"aud{Guid.NewGuid():N}"[..12];
            var campaign = await marketing.PostAsJsonAsync("/admin/campaigns", new { cid, name = "Audit campaign" });
            Assert.Equal(HttpStatusCode.Created, campaign.StatusCode);
            var campaignId = (await campaign.Content.ReadFromJsonAsync<IdDto>())!.Id;
            await OneEntryAsync("marketing.campaign.create", campaignId.ToString(), actor);
            Assert.Equal(HttpStatusCode.OK, (await marketing.PostAsync($"/admin/campaigns/{campaignId}/activate", null)).StatusCode);
            await OneEntryAsync("marketing.campaign.activate", campaignId.ToString(), actor);

            var content = await marketing.PostAsJsonAsync($"/admin/content?tenantId={Tenant}", new { key = $"page-{Guid.NewGuid():N}", payload = "{\"secret\":\"body\"}" });
            Assert.Equal(HttpStatusCode.Created, content.StatusCode);
            var contentId = (await content.Content.ReadFromJsonAsync<IdDto>())!.Id;
            await OneEntryAsync("marketing.content.create", contentId.ToString(), actor);
            Assert.Equal(HttpStatusCode.OK, (await marketing.PostAsync($"/admin/content/{contentId}/publish?tenantId={Tenant}", null)).StatusCode);
            var published = await OneEntryAsync("marketing.content.publish", contentId.ToString(), actor);
            Assert.DoesNotContain("body", published.Summary); // the payload is not copied into the trail
        }

        using var payments = Operator(fixture.Payments.CreateClient(), actor);
        var storefrontId = Guid.CreateVersion7();
        var schedule = await payments.PutAsJsonAsync($"/admin/billing-schedules/{storefrontId}", new { dailyRunTime = "03:30:00", enabled = true });
        Assert.Equal(HttpStatusCode.OK, schedule.StatusCode);
        var entry = await OneEntryAsync("payments.billing_schedule.configure", storefrontId.ToString(), actor);
        Assert.Contains("03:30:00", entry.Summary);
        // A bad time is refused and records nothing.
        var other = Guid.CreateVersion7();
        Assert.Equal(HttpStatusCode.BadRequest,
            (await payments.PutAsJsonAsync($"/admin/billing-schedules/{other}", new { dailyRunTime = "not-a-time", enabled = true })).StatusCode);
        await AssertNoEntryAsync("payments.billing_schedule.configure", other.ToString());
    }

    [Fact]
    public async Task Catalog_product_type_policy_and_identity_rbac_and_mfa_changes_are_audited()
    {
        var staff = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "admin", platformAdmin: true);

        using (var catalog = Operator(fixture.Catalog.CreateClient(), staff))
        {
            var update = await catalog.PutAsJsonAsync("/admin/product-types",
                new { tenantId = Tenant, requiresShippingTypes = new[] { "Physical" } });
            Assert.Equal(HttpStatusCode.OK, update.StatusCode);
            Assert.NotEmpty(await WaitAsync("catalog.product_type_policy.update"));
        }

        using var identity = fixture.Identity.CreateClient();
        identity.DefaultRequestHeaders.Add(InternalClaimsAuth.HeaderName, fixture.MintInternalClaims(staff, "admin", platformAdmin: true));

        var key = $"audit-{Guid.NewGuid():N}"[..16];
        var created = await identity.PostAsJsonAsync("/admin/rbac/roles", new { key, name = "Audit role", permissionKeys = new[] { "rbac.role.view" } });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var roleId = (await created.Content.ReadFromJsonAsync<RoleDto>())!.Id;

        var set = await identity.PutAsJsonAsync($"/admin/rbac/roles/{roleId}/permissions", new { permissionKeys = new[] { "rbac.role.view", "user.view" } });
        Assert.Equal(HttpStatusCode.OK, set.StatusCode);
        var permissions = await OneEntryAsync("identity.role.set_permissions", roleId.ToString(), staff);
        Assert.Contains("[rbac.role.view] -> [rbac.role.view, user.view]", permissions.Summary);

        // Unknown permission keys are refused (400/422) and record nothing further.
        Assert.False((await identity.PutAsJsonAsync($"/admin/rbac/roles/{roleId}/permissions", new { permissionKeys = new[] { "no.such.permission" } })).IsSuccessStatusCode);
        Assert.Single(await EntriesAsync("identity.role.set_permissions", roleId.ToString()));

        Assert.Equal(HttpStatusCode.NoContent, (await identity.DeleteAsync($"/admin/rbac/roles/{roleId}")).StatusCode);
        await OneEntryAsync("identity.role.delete", roleId.ToString(), staff);

        var policy = await identity.PutAsJsonAsync("/mfa/policy", new { policy = 1 });
        Assert.Equal(HttpStatusCode.OK, policy.StatusCode);
        await OneEntryAsync("identity.mfa.set_policy", Tenant.ToString(), staff);
    }

    private async Task<List<AuditEntryDto>> WaitAsync(string action)
    {
        List<AuditEntryDto> found = [];
        await Eventually.UntilAsync(
            async () => (found = await EntriesAsync(action)).Count > 0,
            () => new TimeoutException($"No '{action}' audit entry under tenant {Tenant}."),
            TimeSpan.FromSeconds(20), TimeSpan.FromMilliseconds(250));
        return found;
    }

    private sealed record IdDto(Guid Id);
    private sealed record LocationDto(Guid Id);
    private sealed record StockDto(Guid Id);
    private sealed record HoldDto(Guid Id);
    private sealed record CarrierDto(Guid Id);
    private sealed record BalanceDto(Guid Id);
    private sealed record RoleDto(Guid Id);
}
