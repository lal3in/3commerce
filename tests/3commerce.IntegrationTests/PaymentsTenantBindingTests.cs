using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Domain.Ledger;
using ThreeCommerce.Payments.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Audit D1 (ADR-0091): Payments' admin surfaces act only for the caller's own tenant. A NON-platform tenant admin of
/// tenant B (a real Identity membership + built-in role in B, decided by the in-process PDP) gets a 404 on tenant A's
/// payment refunds, payment accounts, payout bank accounts and subscriptions loaded by id, a 403 <c>tenant_forbidden</c>
/// when it names tenant A, and never sees tenant A's ledger postings. Tenant A's own admin, and platform staff (the
/// <c>master</c> role, <see cref="InternalClaimsAuth.CanActForTenant"/>) acting for tenant A, succeed — and the refund is
/// recorded and audited under tenant A, not the host default. Payout bank-account approval is four-eyes.
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase4Collection.Name)]
public class PaymentsTenantBindingTests(Phase4Fixture fixture)
{
    private sealed record AuditEntryDto(
        Guid Id, long Sequence, DateTimeOffset OccurredAt, Guid? ActorId, string? ActorRole,
        string Action, string ResourceType, string ResourceId, string Outcome, string? Summary);

    private sealed record LineDto(string AccountCode, long DebitMinor, long CreditMinor);
    private sealed record EntryDto(Guid Id, string Description, string Reference, string Currency, DateTimeOffset CreatedAt, List<LineDto> Lines);
    private sealed record BalanceDto(string AccountCode, string Currency, long DebitMinor, long CreditMinor, long NetMinor);
    private sealed record IdDto(Guid Id, Guid TenantId, string State);
    private sealed record RefundResponseDto(Guid RefundId);

    /// <summary>Tenant A's seeded money: an order payment, a usage charge's payment, a store with a posted sale, a payment
    /// account, a pending payout bank account and a subscription.</summary>
    private sealed record TenantAData(
        Guid Tenant, Guid OrderId, string ChargeReference, Guid Store, string Currency, Guid AccountId, Guid BankAccountId,
        Guid SubscriptionId);

    [Fact]
    public async Task A_tenant_b_admin_cannot_reach_tenant_a_refunds_ledger_accounts_payouts_or_subscriptions()
    {
        var a = await SeedTenantAAsync();
        var tenantB = Guid.CreateVersion7();
        var adminB = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "admin", tenantId: tenantB);
        using var b = Client(adminB, "admin", tenantB);

        // Refunds: tenant A's order and charge are "not found" for tenant B — and nothing reaches the refund path.
        await AssertNotFoundAsync(await b.SendAsync(Refund(a.OrderId, null)));
        await AssertNotFoundAsync(await b.SendAsync(Refund(Guid.Empty, a.ChargeReference)));

        // Ledger: tenant A's store postings are invisible, and naming tenant A is refused.
        Assert.DoesNotContain(await EntriesAsync(b, $"?currency={a.Currency}"), e => Touches(e, a.Store));
        Assert.DoesNotContain(await BalancesAsync(b), l => l.AccountCode.Contains(LedgerTenantView.StoreToken(a.Store)));
        await AssertTenantForbiddenAsync(await b.GetAsync($"/admin/ledger/entries?tenantId={a.Tenant}"));
        await AssertTenantForbiddenAsync(await b.GetAsync($"/admin/ledger/balances?tenantId={a.Tenant}"));
        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync($"/admin/ledger/storefronts/{a.Store}/chart")).StatusCode);

        // Payment accounts: listing A is refused; A's account by id is not found for every action; creating in A is refused.
        await AssertTenantForbiddenAsync(await b.GetAsync($"/admin/payment-accounts?tenantId={a.Tenant}"));
        Assert.DoesNotContain((await b.GetFromJsonAsync<List<IdDto>>("/admin/payment-accounts"))!, x => x.Id == a.AccountId);
        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync($"/admin/payment-accounts/{a.AccountId}/readiness")).StatusCode);
        foreach (var action in new[] { "submit", "activate", "suspend", "archive", "make-default" })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await b.PostAsync($"/admin/payment-accounts/{a.AccountId}/{action}", null)).StatusCode);
        }

        Assert.Equal(HttpStatusCode.NotFound, (await b.PutAsJsonAsync($"/admin/payment-accounts/{a.AccountId}",
            new { name = "hijacked", provider = "stripe", mode = 1 })).StatusCode);
        await AssertTenantForbiddenAsync(await b.PostAsJsonAsync("/admin/payment-accounts",
            new { tenantId = a.Tenant, storefrontId = a.Store, name = "Planted", provider = "stripe", mode = 1, isDefaultForStorefront = true }));

        // Supplier payouts: same — 403 naming A, 404 for A's bank account by id (approve included).
        await AssertTenantForbiddenAsync(await b.GetAsync($"/admin/supplier-payouts/bank-accounts?tenantId={a.Tenant}"));
        await AssertTenantForbiddenAsync(await b.GetAsync($"/admin/supplier-payouts/instructions?tenantId={a.Tenant}"));
        Assert.Equal(HttpStatusCode.NotFound, (await b.PostAsJsonAsync(
            $"/admin/supplier-payouts/bank-accounts/{a.BankAccountId}/approve", new { reason = "not mine" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.PostAsJsonAsync(
            $"/admin/supplier-payouts/bank-accounts/{a.BankAccountId}/reject", new { reason = "not mine" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.PutAsJsonAsync($"/admin/supplier-payouts/bank-accounts/{a.BankAccountId}",
            BankDetails("vault://bank/hijack"))).StatusCode);
        await AssertTenantForbiddenAsync(await b.PostAsJsonAsync("/admin/supplier-payouts/bank-accounts",
            BankAccount(a.Tenant, "vault://bank/planted")));

        // Subscriptions: naming A is refused; A's subscription is not found in B (detail, renew, cancel).
        await AssertTenantForbiddenAsync(await b.GetAsync($"/admin/subscriptions/?tenantId={a.Tenant}"));
        await AssertTenantForbiddenAsync(await b.SendAsync(Renew($"/admin/subscriptions/{a.SubscriptionId}/renew?tenantId={a.Tenant}")));
        Assert.Equal(HttpStatusCode.NotFound, (await b.GetAsync($"/admin/subscriptions/{a.SubscriptionId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.SendAsync(Renew($"/admin/subscriptions/{a.SubscriptionId}/renew"))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await b.PostAsync($"/admin/subscriptions/{a.SubscriptionId}/cancel", null)).StatusCode);

        // Nothing of A's moved.
        using var scope = fixture.Payments.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        Assert.False(await db.Refunds.AnyAsync(r => r.TenantId == a.Tenant));
        Assert.Equal(PaymentAccountState.Draft, (await db.PaymentAccounts.SingleAsync(x => x.Id == a.AccountId)).State);
        Assert.Equal(SupplierBankAccountState.PendingApproval, (await db.SupplierBankAccounts.SingleAsync(x => x.Id == a.BankAccountId)).State);
        Assert.Equal(SubscriptionStatus.Active, (await db.Subscriptions.SingleAsync(x => x.Id == a.SubscriptionId)).Status);
    }

    [Fact]
    public async Task Tenant_a_admin_and_platform_staff_acting_for_tenant_a_refund_under_tenant_a()
    {
        var a = await SeedTenantAAsync();
        var adminA = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "admin", tenantId: a.Tenant);
        using var own = Client(adminA, "admin", a.Tenant);

        // Tenant A's own (non-platform) admin: sees its books and accounts, and refunds its payment.
        Assert.Contains(await EntriesAsync(own, $"?currency={a.Currency}"), e => Touches(e, a.Store));
        Assert.Contains((await own.GetFromJsonAsync<List<IdDto>>("/admin/payment-accounts"))!, x => x.Id == a.AccountId);
        var ownRefund = await own.SendAsync(Refund(a.OrderId, null, amount: 1_000));
        Assert.Equal(HttpStatusCode.Accepted, ownRefund.StatusCode);
        var ownRefundId = (await ownRefund.Content.ReadFromJsonAsync<RefundResponseDto>())!.RefundId;

        // Platform staff (master role) whose own tenant is the host default, acting for tenant A (CanActForTenant).
        var staff = await PdpTestSupport.SeedStaffUserAsync(fixture.Identity, "admin", platformAdmin: true);
        using var platform = Client(staff, InternalClaimsAuth.MasterRole, PdpTestSupport.DefaultTenant);
        Assert.Contains(await EntriesAsync(platform, $"?currency={a.Currency}&tenantId={a.Tenant}"), e => Touches(e, a.Store));
        Assert.Contains((await platform.GetFromJsonAsync<List<IdDto>>($"/admin/payment-accounts?tenantId={a.Tenant}"))!, x => x.Id == a.AccountId);
        Assert.Equal(HttpStatusCode.OK, (await platform.GetAsync($"/admin/subscriptions/{a.SubscriptionId}?tenantId={a.Tenant}")).StatusCode);
        var staffRefund = await platform.SendAsync(Refund(Guid.Empty, a.ChargeReference, amount: 500));
        Assert.Equal(HttpStatusCode.Accepted, staffRefund.StatusCode);
        var staffRefundId = (await staffRefund.Content.ReadFromJsonAsync<RefundResponseDto>())!.RefundId;

        // Both refunds executed against tenant A's payments and are recorded under tenant A …
        await Eventually.UntilAsync(
            async () =>
            {
                using var scope = fixture.Payments.Services.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
                return await db.Refunds.CountAsync(r => (r.Id == ownRefundId || r.Id == staffRefundId) && r.TenantId == a.Tenant) == 2;
            },
            () => new TimeoutException("tenant A's refunds were not executed under tenant A."),
            TimeSpan.FromSeconds(30),
            TimeSpan.FromMilliseconds(250));

        // … and audited under tenant A (its timeline), not the host default.
        await WaitForAuditAsync(a.Tenant, "payments.refund.request", ownRefundId.ToString());
        await WaitForAuditAsync(a.Tenant, "payments.refund.request", staffRefundId.ToString());

        // The host default tenant's (non-staff) admin does not see tenant A's books either.
        using var host = Client(Guid.CreateVersion7(), "admin", PdpTestSupport.DefaultTenant);
        Assert.DoesNotContain(await EntriesAsync(host, $"?currency={a.Currency}"), e => Touches(e, a.Store));
    }

    [Fact]
    public async Task A_payout_bank_account_is_never_approved_by_its_creator_or_its_last_editor()
    {
        var tenant = Guid.CreateVersion7();
        var maker = Guid.CreateVersion7();
        var editor = Guid.CreateVersion7();
        using var makerClient = Client(maker, "admin", tenant);
        using var editorClient = Client(editor, "admin", tenant);
        using var checker = Client(Guid.CreateVersion7(), "admin", tenant);

        var created = await (await makerClient.PostAsJsonAsync("/admin/supplier-payouts/bank-accounts",
            BankAccount(tenant, "vault://bank/four-eyes"))).Content.ReadFromJsonAsync<IdDto>();
        Assert.Equal(tenant, created!.TenantId);

        var self = await makerClient.PostAsJsonAsync($"/admin/supplier-payouts/bank-accounts/{created.Id}/approve", new { reason = "mine" });
        await AssertProblemAsync(self, HttpStatusCode.Forbidden, "four_eyes_required");

        // Another operator re-keys it: that editor can't approve it either; a third operator can.
        (await editorClient.PutAsJsonAsync($"/admin/supplier-payouts/bank-accounts/{created.Id}", BankDetails("vault://bank/rekeyed")))
            .EnsureSuccessStatusCode();
        await AssertProblemAsync(
            await editorClient.PostAsJsonAsync($"/admin/supplier-payouts/bank-accounts/{created.Id}/approve", new { reason = "I re-keyed it" }),
            HttpStatusCode.Forbidden, "four_eyes_required");
        await AssertProblemAsync(
            await makerClient.PostAsJsonAsync($"/admin/supplier-payouts/bank-accounts/{created.Id}/approve", new { reason = "mine" }),
            HttpStatusCode.Forbidden, "four_eyes_required");

        var approved = await checker.PostAsJsonAsync($"/admin/supplier-payouts/bank-accounts/{created.Id}/approve", new { reason = "verified" });
        Assert.Equal(HttpStatusCode.OK, approved.StatusCode);
        Assert.Equal("Active", (await approved.Content.ReadFromJsonAsync<IdDto>())!.State);

        // The refused self-approval is a Denied audit entry under the account's tenant.
        await WaitForAuditAsync(tenant, "payments.supplier_bank_account.approve", created.Id.ToString(), outcome: "Denied", actor: maker);
    }

    // ---- seeding ------------------------------------------------------------------------------------------------

    private async Task<TenantAData> SeedTenantAAsync()
    {
        var tenant = Guid.CreateVersion7();
        var store = Guid.CreateVersion7();
        var orderId = Guid.CreateVersion7();
        var charge = $"overage-{Guid.NewGuid():N}";
        // A currency of its own, so the ledger assertions see only this test's postings.
        var currency = "Q" + (char)('A' + Random.Shared.Next(26)) + (char)('A' + Random.Shared.Next(26));
        var now = DateTimeOffset.UtcNow;

        await fixture.SeedSucceededPaymentAsync(orderId, grossMinor: 10_000, taxMinor: 0, tenantId: tenant);
        await fixture.SeedChargePaymentAsync(charge, 2_000, tenant);

        using var scope = fixture.Payments.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<PaymentsDbContext>();
        db.StorefrontLedgerAccounts.Add(new StorefrontLedgerAccounts
        {
            StorefrontId = store,
            TenantId = tenant,
            ReceivableAccountCode = $"receivable.store-{store:N}",
            RevenueAccountCode = $"revenue.store-{store:N}",
            TaxAccountCode = $"tax.store-{store:N}",
            UpdatedAt = now,
        });
        db.JournalEntries.Add(Ledger.Sale(
            orderId, grossMinor: 10_000, taxMinor: 0, feeMinor: 0, currency, now, provider: "stripe",
            revenueAccount: $"revenue.store-{store:N}", taxAccount: $"tax.store-{store:N}",
            receivableAccount: $"receivable.store-{store:N}", storefrontId: store, reference: orderId.ToString()));
        var account = PaymentAccount.Create(tenant, store, "Tenant A acquirer", "stripe", PaymentProviderMode.Test, isDefaultForStorefront: true, null, now);
        db.PaymentAccounts.Add(account);
        var bank = SupplierBankAccount.Create(tenant, Guid.CreateVersion7(), "A's supplier", "AU", "***-1", "****1", "vault://bank/a", now, Guid.CreateVersion7());
        db.SupplierBankAccounts.Add(bank);
        var subscription = Subscription.Start(tenant, orderId, "a-customer@example.test", Guid.CreateVersion7(), null, BillingPeriod.Monthly, 2_000, "EUR", now);
        db.Subscriptions.Add(subscription);
        await db.SaveChangesAsync();

        return new TenantAData(tenant, orderId, charge, store, currency, account.Id, bank.Id, subscription.Id);
    }

    // ---- helpers ------------------------------------------------------------------------------------------------

    private HttpClient Client(Guid userId, string role, Guid tenant)
    {
        var client = fixture.Payments.CreateClient();
        client.DefaultRequestHeaders.Add(InternalClaimsAuth.HeaderName, fixture.MintInternalClaims(userId, role, tenantId: tenant.ToString()));
        return client;
    }

    private static HttpRequestMessage Refund(Guid orderId, string? chargeReference, long amount = 100) =>
        new(HttpMethod.Post, "/admin/refunds")
        {
            Content = JsonContent.Create(new { orderId, amountMinor = amount, reason = "tenant binding", chargeReference }),
            Headers = { { "Idempotency-Key", $"d1-{Guid.NewGuid():N}" } },
        };

    // An operator's Renew carries an Idempotency-Key (audit E3, ADR-0096): without one it is a 400 before any tenant check.
    private static HttpRequestMessage Renew(string url) =>
        new(HttpMethod.Post, url) { Headers = { { "Idempotency-Key", $"d1-renew-{Guid.NewGuid():N}" } } };

    private static object BankAccount(Guid tenant, string token) => new
    {
        tenantId = tenant,
        supplierEntityId = Guid.CreateVersion7(),
        accountName = "Supplier settlement",
        bankCountry = "AU",
        routingNumberMasked = "***-123",
        accountNumberMasked = "******9876",
        accountTokenRef = token,
    };

    private static object BankDetails(string token) => new
    {
        accountName = "Supplier settlement",
        bankCountry = "AU",
        routingNumberMasked = "***-999",
        accountNumberMasked = "******1111",
        accountTokenRef = token,
    };

    private static bool Touches(EntryDto entry, Guid store) =>
        entry.Lines.Any(l => l.AccountCode.Contains(LedgerTenantView.StoreToken(store)));

    private static async Task<List<EntryDto>> EntriesAsync(HttpClient client, string query) =>
        (await client.GetFromJsonAsync<List<EntryDto>>($"/admin/ledger/entries{query}"))!;

    private static async Task<List<BalanceDto>> BalancesAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<List<BalanceDto>>("/admin/ledger/balances"))!;

    private static async Task AssertNotFoundAsync(HttpResponseMessage response) =>
        Assert.True(response.StatusCode == HttpStatusCode.NotFound,
            $"expected 404, got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");

    private static Task AssertTenantForbiddenAsync(HttpResponseMessage response) =>
        AssertProblemAsync(response, HttpStatusCode.Forbidden, AdminTenant.ForbiddenErrorCode);

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status, string errorCode)
    {
        var raw = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == status, $"expected {(int)status}, got {(int)response.StatusCode}: {raw}");
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(errorCode, JsonDocument.Parse(raw).RootElement.GetProperty("errorCode").GetString());
    }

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
                    $"/admin/audit?tenantId={tenant}&action={action}&resourceId={resourceId}&outcome={outcome}");
                return entries?.Any(e => actor is null || e.ActorId == actor) == true;
            },
            () => new TimeoutException($"No {outcome} '{action}' audit entry for {resourceId} under tenant {tenant}."),
            TimeSpan.FromSeconds(20),
            TimeSpan.FromMilliseconds(250));
    }
}
