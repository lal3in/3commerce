using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ThreeCommerce.BuildingBlocks.Contracts.Identity;
using ThreeCommerce.BuildingBlocks.Contracts.Ordering;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;
using ThreeCommerce.Entitlement.Infrastructure;
using ThreeCommerce.Payments.Infrastructure;
using ThreeCommerce.Usage.Domain;
using ThreeCommerce.Usage.Infrastructure;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// Audit F-C + F-Q (ADR-0099). Email-keyed customer surfaces (entitlements, usage, usage charges, subscriptions) need a
/// VERIFIED email — an unverified one (anyone can register someone else's address) is 403 <c>email_unverified</c> — and
/// when a user's verified email is changed the records keyed to the old address are re-keyed to the new one.
/// </summary>
[Trait("Category", "Integration")]
[Collection(Phase4Collection.Name)]
public class EmailKeyedMeSurfaceTests(Phase4Fixture fixture)
{
    private static readonly ShipToInfo Ship = new("Buyer", "1 St", "Sydney", "2000", "AU");

    private HttpClient Client(WebApplicationFactoryHost host, string email, Guid tenant, bool verified)
    {
        var client = host switch
        {
            WebApplicationFactoryHost.Entitlement => fixture.Entitlement.CreateClient(),
            WebApplicationFactoryHost.Usage => fixture.Usage.CreateClient(),
            _ => fixture.Payments.CreateClient(),
        };
        client.DefaultRequestHeaders.Add(
            InternalClaimsAuth.HeaderName, fixture.MintInternalClaims(Guid.NewGuid(), "customer", email, tenant.ToString(), emailVerified: verified));
        return client;
    }

    private enum WebApplicationFactoryHost { Entitlement, Usage, Payments }

    [Theory]
    [InlineData(WebApplicationFactoryHost.Entitlement, "GET", "/me/entitlements")]
    [InlineData(WebApplicationFactoryHost.Usage, "GET", "/me/usage")]
    [InlineData(WebApplicationFactoryHost.Usage, "PUT", "/me/usage/autoload")]
    [InlineData(WebApplicationFactoryHost.Payments, "GET", "/me/usage-charges")]
    [InlineData(WebApplicationFactoryHost.Payments, "GET", "/me/usage-charges/ref-1")]
    [InlineData(WebApplicationFactoryHost.Payments, "POST", "/me/usage-charges/ref-1/pay")]
    [InlineData(WebApplicationFactoryHost.Payments, "GET", "/me/subscriptions")]
    [InlineData(WebApplicationFactoryHost.Payments, "GET", "/me/subscriptions/00000000-0000-0000-0000-000000000009")]
    [InlineData(WebApplicationFactoryHost.Payments, "POST", "/me/subscriptions/00000000-0000-0000-0000-000000000009/pay")]
    public async Task An_unverified_email_is_403_email_unverified_and_a_verified_one_is_let_through(WebApplicationFactoryHost host, string method, string route)
    {
        var tenant = Guid.NewGuid();
        var body = method == "GET" ? null : JsonContent.Create(new { });

        using var unverified = Client(host, "victim@example.com", tenant, verified: false);
        var refused = await unverified.SendAsync(new HttpRequestMessage(new HttpMethod(method), route) { Content = body });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        using var problem = JsonDocument.Parse(await refused.Content.ReadAsStringAsync());
        Assert.Equal(CustomerClaims.EmailUnverifiedErrorCode, problem.RootElement.GetProperty("errorCode").GetString());

        // Verified: the filter lets the call through to the handler — whatever it answers (200 / 400 / 404), never the 403.
        using var verified = Client(host, "victim@example.com", tenant, verified: true);
        var allowed = await verified.SendAsync(new HttpRequestMessage(new HttpMethod(method), route) { Content = method == "GET" ? null : JsonContent.Create(new { }) });
        Assert.NotEqual(HttpStatusCode.Forbidden, allowed.StatusCode);
        Assert.NotEqual(HttpStatusCode.Unauthorized, allowed.StatusCode);
        if (method == "GET" && !route.Contains("ref-1", StringComparison.Ordinal) && !route.EndsWith("0009", StringComparison.Ordinal))
        {
            Assert.Equal(HttpStatusCode.OK, allowed.StatusCode);
        }
    }

    [Fact]
    public async Task Changing_a_verified_email_re_keys_entitlements_usage_and_subscriptions_to_the_new_address()
    {
        var tenant = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var oldEmail = $"old-{Guid.NewGuid():N}@example.com";
        var newEmail = $"new-{Guid.NewGuid():N}@example.com";

        await fixture.PublishAsync(new OrderConfirmed(Guid.CreateVersion7(), tenant, oldEmail, 1500, "EUR", Ship, new List<OrderLineInfo>
        {
            new(Guid.NewGuid(), null, null, "E-book", 1, FulfilmentType.DigitalDownload, BillingMode.OneTime, 1500),
        }));
        await using (var scope = fixture.Usage.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<UsageService>()
                .ProvisionAsync(tenant, oldEmail, MeterType.Token, 100, false, 5, "AUD", null, default);
        }

        await using (var scope = fixture.Payments.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<SubscriptionService>().StartAsync(new SubscriptionRequested(
                tenant, Guid.CreateVersion7(), oldEmail, Guid.CreateVersion7(), null, BillingPeriod.Monthly, 2_200, "AUD"), default);
        }

        await Eventually.PollAsync(async () => await EntitlementCountAsync(tenant, oldEmail) == 1, interval: TimeSpan.FromMilliseconds(300));

        await fixture.PublishAsync(new UserEmailChanged(tenant, userId, oldEmail, newEmail));

        await Eventually.PollAsync(
            async () => await EntitlementCountAsync(tenant, newEmail) == 1 && await BalanceCountAsync(tenant, newEmail) == 1 && await SubscriptionCountAsync(tenant, newEmail) == 1,
            interval: TimeSpan.FromMilliseconds(300));

        // Nothing stays under the freed address, so whoever registers it later finds nothing.
        Assert.Equal(0, await EntitlementCountAsync(tenant, oldEmail));
        Assert.Equal(0, await BalanceCountAsync(tenant, oldEmail));
        Assert.Equal(0, await SubscriptionCountAsync(tenant, oldEmail));

        // A redelivery changes nothing.
        await fixture.PublishAsync(new UserEmailChanged(tenant, userId, oldEmail, newEmail));
        await Task.Delay(500);
        Assert.Equal(1, await EntitlementCountAsync(tenant, newEmail));
    }

    private async Task<int> EntitlementCountAsync(Guid tenant, string email)
    {
        await using var scope = fixture.Entitlement.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<EntitlementDbContext>().Entitlements
            .CountAsync(e => e.TenantId == tenant && e.CustomerEmail == email);
    }

    private async Task<int> BalanceCountAsync(Guid tenant, string email)
    {
        await using var scope = fixture.Usage.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<UsageDbContext>().UsageBalances
            .CountAsync(b => b.TenantId == tenant && b.CustomerEmail == email);
    }

    private async Task<int> SubscriptionCountAsync(Guid tenant, string email)
    {
        await using var scope = fixture.Payments.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<PaymentsDbContext>().Subscriptions
            .CountAsync(s => s.TenantId == tenant && s.CustomerEmail == email);
    }
}
