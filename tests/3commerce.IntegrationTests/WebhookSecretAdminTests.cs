using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Webhook secret registry admin (def_2 / mt6_7): secrets are write-only — every response is masked — and deactivation
/// removes them from rotation while keeping the row.
/// <para>
/// Audit D2 (money F18, ADR-0092): the registry is platform staff only. A tenant admin — of another tenant or of the
/// platform's own — is refused every route (403 <c>permission_denied</c>, before any step-up prompt) and changes nothing; a
/// platform admin registers and deactivates after a step-up, each audited. End to end through <c>/webhooks/stripe</c>: a
/// payment settled through tenant A's account is applied only by a delivery signed with one of A's secrets — tenant B's
/// account secret verifies but books nothing (202) — and rotation keeps the old secret working until it is deactivated.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase4Collection.Name)]
public class WebhookSecretAdminTests(Phase4Fixture fixture)
{
    private sealed record SecretDto(Guid Id, string Provider, string Masked, string? Label, bool Active,
        DateTimeOffset CreatedAt, DateTimeOffset? DeactivatedAt, Guid? PaymentAccountId);

    private sealed record AuditEntryDto(Guid Id, Guid? ActorId, string Action, string ResourceType, string ResourceId, string Outcome);

    private HttpClient Client(string claims)
    {
        var client = fixture.Payments.CreateClient();
        client.DefaultRequestHeaders.Add(InternalClaimsAuth.HeaderName, claims);
        return client;
    }

    private async Task<(Guid UserId, HttpClient Client)> PlatformAdminAsync()
    {
        var staff = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "admin", platformAdmin: true);
        return (staff, Client(fixture.MintInternalClaims(staff, "admin")));
    }

    [Fact]
    public async Task Secrets_are_write_only_and_deactivation_ends_rotation_each_change_audited()
    {
        var (staff, admin) = await PlatformAdminAsync();
        using var _ = admin;
        var secretValue = $"whsec_integration_{Guid.NewGuid():N}";

        // Create: the response is masked — the raw value never comes back.
        var create = await admin.PostAsJsonAsync("/admin/webhook-secrets",
            new { provider = "Stripe", secret = secretValue, label = "rotation test" });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = (await create.Content.ReadFromJsonAsync<SecretDto>())!;
        Assert.Equal("stripe", created.Provider); // normalized
        Assert.True(created.Active);
        Assert.Null(created.PaymentAccountId); // a platform secret
        Assert.DoesNotContain(secretValue, created.Masked);
        Assert.StartsWith("whse", created.Masked);
        Assert.EndsWith(secretValue[^4..], created.Masked);
        await WaitForAuditAsync(Phase4Fixture.DefaultTenantId, "payments.webhook_secret.register", created.Id.ToString(), actor: staff);

        // Listing is masked too.
        var listed = (await admin.GetFromJsonAsync<List<SecretDto>>("/admin/webhook-secrets?provider=stripe"))!;
        var row = Assert.Single(listed, s => s.Id == created.Id);
        Assert.DoesNotContain(secretValue, row.Masked);

        // Deactivate: leaves the row, flags it out of rotation; a second deactivate 404s.
        Assert.Equal(HttpStatusCode.NoContent,
            (await admin.PostAsync($"/admin/webhook-secrets/{created.Id}/deactivate", null)).StatusCode);
        await WaitForAuditAsync(Phase4Fixture.DefaultTenantId, "payments.webhook_secret.deactivate", created.Id.ToString(), actor: staff);
        var after = (await admin.GetFromJsonAsync<List<SecretDto>>("/admin/webhook-secrets?provider=stripe"))!;
        var deactivated = Assert.Single(after, s => s.Id == created.Id);
        Assert.False(deactivated.Active);
        Assert.NotNull(deactivated.DeactivatedAt);
        Assert.Equal(HttpStatusCode.NotFound,
            (await admin.PostAsync($"/admin/webhook-secrets/{created.Id}/deactivate", null)).StatusCode);
    }

    [Fact]
    public async Task A_platform_admin_still_needs_a_fresh_step_up()
    {
        var staff = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "admin", platformAdmin: true);
        using var stale = Client(fixture.MintInternalClaims(staff, "admin", stepUp: StepUpClaims.Stale));

        var response = await stale.PostAsJsonAsync("/admin/webhook-secrets", new { provider = "stripe", secret = $"whsec_{Guid.NewGuid():N}" });

        await AssertProblemAsync(response, "step_up_required");
    }

    [Fact]
    public async Task A_tenant_admin_is_refused_every_route_before_any_step_up_and_changes_nothing()
    {
        var (_, platform) = await PlatformAdminAsync();
        using var __ = platform;
        var existing = (await (await platform.PostAsJsonAsync("/admin/webhook-secrets",
            new { provider = "stripe", secret = $"whsec_{Guid.NewGuid():N}", label = "the real one" })).Content.ReadFromJsonAsync<SecretDto>())!;

        // A tenant's own admin (all tenant permissions, not platform staff) — of another tenant, and of the default tenant.
        var tenantB = Guid.CreateVersion7();
        var adminB = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "admin", tenantId: tenantB);
        var defaultTenantAdmin = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "admin");
        foreach (var claims in new[]
                 {
                     fixture.MintInternalClaims(adminB, "admin", tenantId: tenantB.ToString()),
                     fixture.MintInternalClaims(defaultTenantAdmin, "admin"),
                     fixture.MintInternalClaims(adminB, "admin", tenantId: tenantB.ToString(), stepUp: StepUpClaims.Stale),
                 })
        {
            using var tenantAdmin = Client(claims);
            var forged = $"whsec_forged_{Guid.NewGuid():N}";
            await AssertProblemAsync(await tenantAdmin.PostAsJsonAsync("/admin/webhook-secrets", new { provider = "stripe", secret = forged }), "permission_denied");
            await AssertProblemAsync(await tenantAdmin.PostAsync($"/admin/webhook-secrets/{existing.Id}/deactivate", null), "permission_denied");
            await AssertProblemAsync(await tenantAdmin.GetAsync("/admin/webhook-secrets"), "permission_denied");

            using var scope = fixture.Payments.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
            Assert.False(await db.WebhookSecrets.AnyAsync(s => s.Secret == forged));
            Assert.True((await db.WebhookSecrets.SingleAsync(s => s.Id == existing.Id)).Active);
        }

        await WaitForAuditAsync(tenantB, "payments.webhook_secret.manage", $"POST /admin/webhook-secrets", outcome: "Denied", actor: adminB);
    }

    [Fact]
    public async Task Registry_requires_the_admin_role()
    {
        using var client = Client(fixture.MintInternalClaims(Guid.CreateVersion7(), "customer"));

        var response = await client.GetAsync("/admin/webhook-secrets");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_secret_for_an_account_names_an_existing_account_of_its_provider_and_is_audited_under_its_tenant()
    {
        var (staff, admin) = await PlatformAdminAsync();
        using var _ = admin;
        var tenantA = Guid.CreateVersion7();
        var accountA = await SeedAccountAsync(tenantA, "stripe");

        await AssertBadRequestAsync(await admin.PostAsJsonAsync("/admin/webhook-secrets",
            new { provider = "stripe", secret = $"whsec_{Guid.NewGuid():N}", paymentAccountId = Guid.CreateVersion7() }));
        await AssertBadRequestAsync(await admin.PostAsJsonAsync("/admin/webhook-secrets",
            new { provider = "paypal", secret = $"whsec_{Guid.NewGuid():N}", paymentAccountId = accountA }));

        var create = await admin.PostAsJsonAsync("/admin/webhook-secrets",
            new { provider = "stripe", secret = $"whsec_{Guid.NewGuid():N}", paymentAccountId = accountA });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var created = (await create.Content.ReadFromJsonAsync<SecretDto>())!;
        Assert.Equal(accountA, created.PaymentAccountId);
        await WaitForAuditAsync(tenantA, "payments.webhook_secret.register", created.Id.ToString(), actor: staff);
    }

    [Fact]
    public async Task A_payment_is_applied_only_by_its_accounts_secret_and_rotation_keeps_the_old_one_until_deactivated()
    {
        var (_, admin) = await PlatformAdminAsync();
        using var __ = admin;
        Guid tenantA = Guid.CreateVersion7(), tenantB = Guid.CreateVersion7();
        var accountA = await SeedAccountAsync(tenantA, "stripe");
        var accountB = await SeedAccountAsync(tenantB, "stripe");
        string secretA = $"whsec_a_{Guid.NewGuid():N}", secretB = $"whsec_b_{Guid.NewGuid():N}", secretA2 = $"whsec_a2_{Guid.NewGuid():N}";
        var secretAId = await RegisterAsync(admin, secretA, accountA);
        await RegisterAsync(admin, secretB, accountB);
        using var webhooks = fixture.Payments.CreateClient();

        // Tenant B's account secret signs a success for tenant A's payment: verified, but nothing is booked or recorded.
        var first = await SeedPendingPaymentAsync(tenantA, accountA);
        var forged = await webhooks.SendAsync(Stripe(Succeeded($"evt_{Guid.NewGuid():N}", first.Intent), secretB));
        Assert.Equal(HttpStatusCode.Accepted, forged.StatusCode);
        Assert.Equal(PaymentStatus.Pending, await StatusAsync(first.OrderId));

        // A's own secret books it.
        Assert.Equal(HttpStatusCode.OK, (await webhooks.SendAsync(Stripe(Succeeded($"evt_{Guid.NewGuid():N}", first.Intent), secretA))).StatusCode);
        Assert.Equal(PaymentStatus.Succeeded, await StatusAsync(first.OrderId));

        // Rotation: A's new secret is added; the old one still applies A's payments until it is deactivated.
        await RegisterAsync(admin, secretA2, accountA);
        var second = await SeedPendingPaymentAsync(tenantA, accountA);
        Assert.Equal(HttpStatusCode.OK, (await webhooks.SendAsync(Stripe(Succeeded($"evt_{Guid.NewGuid():N}", second.Intent), secretA))).StatusCode);
        Assert.Equal(PaymentStatus.Succeeded, await StatusAsync(second.OrderId));

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/admin/webhook-secrets/{secretAId}/deactivate", null)).StatusCode);
        var third = await SeedPendingPaymentAsync(tenantA, accountA);
        Assert.Equal(HttpStatusCode.BadRequest, (await webhooks.SendAsync(Stripe(Succeeded($"evt_{Guid.NewGuid():N}", third.Intent), secretA))).StatusCode);
        Assert.Equal(PaymentStatus.Pending, await StatusAsync(third.OrderId));
        Assert.Equal(HttpStatusCode.OK, (await webhooks.SendAsync(Stripe(Succeeded($"evt_{Guid.NewGuid():N}", third.Intent), secretA2))).StatusCode);
        Assert.Equal(PaymentStatus.Succeeded, await StatusAsync(third.OrderId));
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private async Task<Guid> SeedAccountAsync(Guid tenantId, string provider)
    {
        using var scope = fixture.Payments.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var account = PaymentAccount.Create(tenantId, Guid.CreateVersion7(), $"D2 {provider} {Guid.NewGuid():N}", provider,
            PaymentProviderMode.Test, isDefaultForStorefront: false, externalAccountRef: null, DateTimeOffset.UtcNow);
        db.PaymentAccounts.Add(account);
        await db.SaveChangesAsync();
        return account.Id;
    }

    private static async Task<Guid> RegisterAsync(HttpClient admin, string secret, Guid accountId)
    {
        var response = await admin.PostAsJsonAsync("/admin/webhook-secrets", new { provider = "stripe", secret, paymentAccountId = accountId });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<SecretDto>())!.Id;
    }

    private async Task<(Guid OrderId, string Intent)> SeedPendingPaymentAsync(Guid tenantId, Guid accountId)
    {
        using var scope = fixture.Payments.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        var orderId = Guid.CreateVersion7();
        var intent = $"pi_d2_{orderId:N}";
        db.Payments.Add(new Payment
        {
            Id = Guid.CreateVersion7(),
            TenantId = tenantId,
            OrderId = orderId,
            PaymentAccountId = accountId,
            PaymentIntentId = intent,
            AmountMinor = 4_200,
            Currency = "EUR",
            Provider = "stripe",
            Status = PaymentStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await db.SaveChangesAsync();
        return (orderId, intent);
    }

    private async Task<PaymentStatus> StatusAsync(Guid orderId)
    {
        using var scope = fixture.Payments.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        return await db.Payments.AsNoTracking().Where(p => p.OrderId == orderId).Select(p => p.Status).SingleAsync();
    }

    // Stripe.net's Event parser needs api_version + request; signed exactly as Stripe does: HMAC-SHA256 over "{t}.{payload}".
    private static string Succeeded(string eventId, string intent) =>
        """{"id":"EVENT","object":"event","api_version":"2025-01-01","request":{"id":"req_d2","idempotency_key":null},"type":"payment_intent.succeeded","data":{"object":{"id":"INTENT","object":"payment_intent","amount_received":4200}}}"""
            .Replace("EVENT", eventId, StringComparison.Ordinal).Replace("INTENT", intent, StringComparison.Ordinal);

    private static HttpRequestMessage Stripe(string payload, string secret)
    {
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var signature = Convert.ToHexStringLower(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes($"{timestamp}.{payload}")));
        var request = new HttpRequestMessage(HttpMethod.Post, "/webhooks/stripe") { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
        request.Headers.Add("Stripe-Signature", $"t={timestamp},v1={signature}");
        return request;
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, string errorCode)
    {
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"{(int)response.StatusCode}: {raw}");
        Assert.Equal(errorCode, JsonDocument.Parse(raw).RootElement.GetProperty("errorCode").GetString());
    }

    private static async Task AssertBadRequestAsync(HttpResponseMessage response) =>
        Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");

    private async Task WaitForAuditAsync(Guid tenant, string action, string resourceId, string outcome = "Success", Guid? actor = null)
    {
        using var audit = fixture.Audit.CreateClient();
        audit.DefaultRequestHeaders.Add(
            InternalClaimsAuth.HeaderName,
            fixture.MintInternalClaims(Guid.CreateVersion7(), InternalClaimsAuth.MasterRole, tenantId: tenant.ToString()));
        await Eventually.UntilAsync(
            async () =>
            {
                var entries = await audit.GetFromJsonAsync<List<AuditEntryDto>>(
                    $"/admin/audit?tenantId={tenant}&action={action}&resourceId={Uri.EscapeDataString(resourceId)}&outcome={outcome}");
                return entries?.Any(e => actor is null || e.ActorId == actor) == true;
            },
            () => new TimeoutException($"No {outcome} '{action}' audit entry for {resourceId} under tenant {tenant}."),
            TimeSpan.FromSeconds(20),
            TimeSpan.FromMilliseconds(250));
    }
}
