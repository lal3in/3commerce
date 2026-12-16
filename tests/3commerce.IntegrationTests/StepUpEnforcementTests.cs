using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.Support.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Step-up MFA on the money + secrets surfaces (ADR-0085, audit B6 / D7): every refund path (Payments
/// <c>POST /admin/refunds</c>, Support's instant refund and RMA approval), payment-account changes, webhook-secret
/// register/deactivate and payout bank-account approval answer <c>403 step_up_required</c> problem+json to a caller whose
/// last second-factor verification is older than 10 minutes, and go through for a freshly stepped-up one. A refused refund
/// burns nothing: the same Idempotency-Key works once the operator has stepped up, and nothing reached the ledger.
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase4Collection.Name)]
public class StepUpEnforcementTests(Phase4Fixture fixture)
{
    private sealed record RmaDto(Guid Id, Guid OrderId, string State);

    [Theory]
    [InlineData("POST", "/admin/payment-accounts")]
    [InlineData("PUT", "/admin/payment-accounts/{id}")]
    [InlineData("POST", "/admin/payment-accounts/{id}/make-default")]
    [InlineData("POST", "/admin/payment-accounts/{id}/activate")]
    [InlineData("POST", "/admin/payment-accounts/{id}/suspend")]
    [InlineData("POST", "/admin/payment-accounts/{id}/archive")]
    [InlineData("POST", "/admin/webhook-secrets")]
    [InlineData("POST", "/admin/webhook-secrets/{id}/deactivate")]
    [InlineData("POST", "/admin/supplier-payouts/bank-accounts/{id}/approve")]
    public async Task Every_sensitive_payments_endpoint_refuses_a_stale_step_up_and_admits_a_fresh_one(string method, string path)
    {
        var url = path.Replace("{id}", Guid.CreateVersion7().ToString());
        // A VALID body: request validation runs before the step-up filter (a malformed body is a 400 either way).
        object body = path switch
        {
            "/admin/payment-accounts" => new
            {
                tenantId = Phase4Fixture.DefaultTenantId, // the caller's own tenant (ADR-0091)
                storefrontId = Guid.CreateVersion7(),
                name = "Step-up",
                provider = "stripe",
                mode = 1,
            },
            "/admin/payment-accounts/{id}" => new { name = "Step-up", provider = "stripe", mode = 1 },
            "/admin/webhook-secrets" => new { provider = "stripe", secret = $"whsec_{Guid.NewGuid():N}" },
            _ when path.EndsWith("/approve") => new { reason = "verified with the supplier" },
            _ => new { },
        };

        // Webhook secrets are platform staff only (audit D2, ADR-0092) — refused before the step-up for anyone else — so
        // those routes are driven by a platform admin; the rest by any operator.
        var operatorId = path.StartsWith("/admin/webhook-secrets", StringComparison.Ordinal)
            ? await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "admin", platformAdmin: true)
            : Guid.CreateVersion7();

        using (var stale = Payments(fixture.MintInternalClaims(operatorId, "admin", stepUp: StepUpClaims.Stale)))
        {
            await AssertStepUpRequiredAsync(await stale.SendAsync(Request(method, url, body)));
        }

        using (var missing = Payments(fixture.MintInternalClaims(operatorId, "admin", stepUp: StepUpClaims.Missing)))
        {
            await AssertStepUpRequiredAsync(await missing.SendAsync(Request(method, url, body)));
        }

        // Fresh: the gate lets it through — the handler answers (created, or 404 for the unknown id), never the 403.
        using var fresh = Payments(fixture.MintInternalClaims(operatorId, "admin"));
        var response = await fresh.SendAsync(Request(method, url, body));
        Assert.NotEqual(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task A_payment_account_is_created_after_a_step_up_and_refused_before()
    {
        var create = new
        {
            tenantId = Phase4Fixture.DefaultTenantId,
            storefrontId = Guid.CreateVersion7(),
            name = "Step-up",
            provider = "stripe",
            mode = 1, // PaymentProviderMode.Test (enums cross HTTP as numbers)
            isDefaultForStorefront = false,
        };

        using (var stale = Payments(fixture.MintInternalClaims(Guid.CreateVersion7(), "admin", stepUp: StepUpClaims.Stale)))
        {
            await AssertStepUpRequiredAsync(await stale.PostAsJsonAsync("/admin/payment-accounts", create));
        }

        using var fresh = Payments(fixture.MintInternalClaims(Guid.CreateVersion7(), "admin"));
        var created = await fresh.PostAsJsonAsync("/admin/payment-accounts", create);
        Assert.True(created.IsSuccessStatusCode, $"create → {(int)created.StatusCode}: {await created.Content.ReadAsStringAsync()}");
    }

    [Fact]
    public async Task A_refund_needs_a_fresh_step_up_and_a_refused_one_burns_neither_key_nor_money()
    {
        var finance = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "finance");
        var orderId = Guid.CreateVersion7();
        await fixture.SeedSucceededPaymentAsync(orderId, grossMinor: 20_000, taxMinor: 0);
        var key = $"stepup-{Guid.NewGuid():N}";

        using (var stale = Payments(fixture.MintInternalClaims(finance, "admin", stepUp: StepUpClaims.Stale)))
        {
            await AssertStepUpRequiredAsync(await stale.SendAsync(RefundRequest(key, orderId)));
        }

        // The same key after the step-up: accepted (the refusal stored nothing under it).
        using var fresh = Payments(fixture.MintInternalClaims(finance, "admin"));
        Assert.Equal(HttpStatusCode.Accepted, (await fresh.SendAsync(RefundRequest(key, orderId))).StatusCode);
    }

    [Fact]
    public async Task Rma_instant_refunds_and_approvals_need_a_fresh_step_up_but_a_return_request_does_not()
    {
        var support = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "support");
        var orderId = Guid.CreateVersion7();
        await fixture.SeedSucceededPaymentAsync(orderId, grossMinor: 5000, taxMinor: 0);
        await fixture.SeedOrderSnapshotAsync(orderId, 5000);

        using var stale = Support(fixture.MintInternalClaims(support, "admin", stepUp: StepUpClaims.Stale));
        await AssertStepUpRequiredAsync(await stale.PostAsJsonAsync("/admin/rmas", new { orderId, reason = "refund please" }));

        // A return REQUEST moves no money: no step-up needed.
        var request = await stale.PostAsJsonAsync("/admin/rmas", new { orderId, reason = "return", autoApprove = false });
        Assert.Equal(HttpStatusCode.Accepted, request.StatusCode);
        var rmaId = (await request.Content.ReadFromJsonAsync<RmaDto>())!.Id;
        await WaitForStateAsync(rmaId, "Requested");

        await AssertStepUpRequiredAsync(await stale.PostAsJsonAsync($"/admin/rmas/{rmaId}/approve", new { requireReturn = false }));
        await WaitForStateAsync(rmaId, "Requested"); // nothing moved

        using var fresh = Support(fixture.MintInternalClaims(support, "admin"));
        Assert.Equal(HttpStatusCode.Accepted,
            (await fresh.PostAsJsonAsync($"/admin/rmas/{rmaId}/approve", new { requireReturn = false })).StatusCode);
        await WaitForStateAsync(rmaId, "RefundIssued");
        Assert.Equal(0, await fixture.PaymentsTrialBalanceAsync());
    }

    private HttpClient Payments(string claims) => With(fixture.Payments.CreateClient(), claims);

    private HttpClient Support(string claims) => With(fixture.Support.CreateClient(), claims);

    private static HttpClient With(HttpClient client, string claims)
    {
        client.DefaultRequestHeaders.Add(InternalClaimsAuth.HeaderName, claims);
        return client;
    }

    private static HttpRequestMessage Request(string method, string url, object body) =>
        new(new HttpMethod(method), url) { Content = JsonContent.Create(body) };

    private static HttpRequestMessage RefundRequest(string key, Guid orderId) =>
        new(HttpMethod.Post, "/admin/refunds")
        {
            Content = JsonContent.Create(new { orderId, amountMinor = 500, reason = "step-up test" }),
            Headers = { { "Idempotency-Key", key } },
        };

    private static async Task AssertStepUpRequiredAsync(HttpResponseMessage response)
    {
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.Forbidden, $"expected 403, got {(int)response.StatusCode}: {raw}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("step_up_required", JsonDocument.Parse(raw).RootElement.GetProperty("errorCode").GetString());
    }

    private async Task WaitForStateAsync(Guid rmaId, string expected)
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
}
