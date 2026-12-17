using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.BuildingBlocks.Infrastructure.Authz;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// The operator's Renew is safe (audit E3 / money F13, ADR-0096), end to end through the real Payments host, the in-process
/// Identity PDP, real Postgres and the bus outbox: an Idempotency-Key is required; an operator without
/// <c>subscription.manage</c> is refused (403 permission_denied) and nothing is charged; a period that has not ended is
/// refused without <c>billEarly=true</c> (409 renewal_not_due); a double click — the same key twice, also at the same time —
/// charges once (a replay returns the stored answer, a concurrent one waits its turn or is told it is in progress); the
/// renewal's audit entry reaches the audit timeline; and a cancelled subscription is never charged (409).
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase4Collection.Name)]
public class SubscriptionRenewEndpointTests(Phase4Fixture fixture)
{
    private sealed record SubscriptionDto(Guid Id, string Status, DateTimeOffset CurrentPeriodEnd);
    private sealed record AuditEntryDto(Guid Id, string Action, string ResourceId, string Outcome);

    [Fact]
    public async Task Renew_needs_a_key_and_the_permission_bills_early_only_when_confirmed_and_a_double_click_charges_once()
    {
        var tenant = Guid.CreateVersion7();
        var subscriptionId = await SeedSubscriptionAsync(tenant);
        var admin = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "admin", tenantId: tenant);
        using var client = Client(admin, "admin", tenant);
        var url = $"/admin/subscriptions/{subscriptionId}/renew";

        // No Idempotency-Key: 400, nothing charged.
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync(url, null)).StatusCode);

        // An operator of the tenant without subscription.manage (the Operations role): 403, nothing charged.
        var ops = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "ops", tenantId: tenant);
        using (var opsClient = Client(ops, "admin", tenant))
        {
            await AssertProblemAsync(await opsClient.SendAsync(Renew(url, "e3-ops")), HttpStatusCode.Forbidden, PermissionGate.DeniedErrorCode);
        }

        // The period runs for another month: refused without the bill-early confirmation.
        await AssertProblemAsync(await client.SendAsync(Renew(url, "e3-not-due")), HttpStatusCode.Conflict, "renewal_not_due");
        Assert.Equal(1, await PeriodsAsync(subscriptionId));

        // Confirmed: charged once — the same key twice AT ONCE (a double click) and once more afterwards.
        var key = $"e3-early-{Guid.NewGuid():N}";
        var clicks = await Task.WhenAll(client.SendAsync(Renew(url + "?billEarly=true", key)), client.SendAsync(Renew(url + "?billEarly=true", key)));
        Assert.Contains(clicks, r => r.StatusCode == HttpStatusCode.OK);
        foreach (var click in clicks.Where(r => r.StatusCode != HttpStatusCode.OK))
        {
            await AssertProblemAsync(click, HttpStatusCode.Conflict, "renewal_in_progress");
        }

        var replay = await client.SendAsync(Renew(url + "?billEarly=true", key));
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        var renewed = (await replay.Content.ReadFromJsonAsync<SubscriptionDto>())!;
        Assert.Equal("Active", renewed.Status);
        Assert.Equal(2, await PeriodsAsync(subscriptionId));                       // ONE new period, one charge
        Assert.Equal(1, await RenewalPaymentsAsync(subscriptionId));

        // The renewal's audit entry (committed with the charge) reaches the tenant's timeline.
        await WaitForAuditAsync(tenant, "payments.subscription.renew", subscriptionId.ToString());

        // Cancelled: never charged again, whatever the operator confirms.
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/admin/subscriptions/{subscriptionId}/cancel", null)).StatusCode);
        await AssertProblemAsync(await client.SendAsync(Renew(url + "?billEarly=true", "e3-cancelled")), HttpStatusCode.Conflict, "subscription_cancelled");
        Assert.Equal(2, await PeriodsAsync(subscriptionId));
        await WaitForAuditAsync(tenant, "payments.subscription.cancel", subscriptionId.ToString());
    }

    private async Task<Guid> SeedSubscriptionAsync(Guid tenant)
    {
        using var scope = fixture.Payments.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var subscription = Subscription.Start(
            tenant, Guid.CreateVersion7(), "e3-customer@example.test", Guid.CreateVersion7(), null, BillingPeriod.Monthly, 2_000, "EUR",
            DateTimeOffset.UtcNow);
        db.Subscriptions.Add(subscription);
        await db.SaveChangesAsync();
        return subscription.Id;
    }

    private async Task<int> PeriodsAsync(Guid subscriptionId)
    {
        using var scope = fixture.Payments.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().SubscriptionRenewals.CountAsync(r => r.SubscriptionId == subscriptionId);
    }

    private async Task<int> RenewalPaymentsAsync(Guid subscriptionId)
    {
        using var scope = fixture.Payments.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().Payments
            .CountAsync(p => p.SubscriptionId == subscriptionId && p.Kind == PaymentKind.Renewal);
    }

    private HttpClient Client(Guid userId, string role, Guid tenant)
    {
        var client = fixture.Payments.CreateClient();
        client.DefaultRequestHeaders.Add(InternalClaimsAuth.HeaderName, fixture.MintInternalClaims(userId, role, tenantId: tenant.ToString()));
        return client;
    }

    private static HttpRequestMessage Renew(string url, string key) =>
        new(HttpMethod.Post, url) { Headers = { { "Idempotency-Key", key } } };

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string errorCode)
    {
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"expected {(int)status}, got {(int)response.StatusCode}: {raw}");
        Assert.Equal(errorCode, JsonDocument.Parse(raw).RootElement.GetProperty("errorCode").GetString());
    }

    private async Task WaitForAuditAsync(Guid tenant, string action, string resourceId)
    {
        using var audit = fixture.Audit.CreateClient();
        audit.DefaultRequestHeaders.Add(
            InternalClaimsAuth.HeaderName,
            fixture.MintInternalClaims(Guid.CreateVersion7(), InternalClaimsAuth.MasterRole, tenantId: tenant.ToString()));
        await Eventually.UntilAsync(
            async () => (await audit.GetFromJsonAsync<List<AuditEntryDto>>(
                $"/admin/audit?tenantId={tenant}&action={action}&resourceId={resourceId}&outcome=Success"))?.Count > 0,
            () => new TimeoutException($"No '{action}' audit entry for {resourceId} under tenant {tenant}."),
            TimeSpan.FromSeconds(20),
            TimeSpan.FromMilliseconds(250));
    }
}
