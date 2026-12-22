using System.Net;
using System.Text;
using Stripe;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Infrastructure.Providers.Mock;
using ThreeCommerce.Payments.Infrastructure.Providers.Stripe;

namespace ThreeCommerce.Payments.Tests;

/// <summary>
/// Audit F-D (ADR-0099): saving a card checks that the provider's payment method is attached to the caller's provider
/// customer. Stripe is exercised against a fake HTTP handler (no network); the mock adapters report no owner.
/// </summary>
public class SavedCardOwnershipTests
{
    [Fact]
    public async Task Stripe_reports_the_customer_a_method_is_attached_to()
    {
        var details = await Provider(customerJson: "\"cus_mine\"").GetPaymentMethodAsync("pm_1", default);

        Assert.Equal("cus_mine", details.OwnerProviderCustomerId);
        Assert.True(details.BelongsTo("cus_mine"));
        Assert.False(details.BelongsTo("cus_someone_else"));
    }

    [Fact]
    public async Task A_method_attached_to_nobody_is_not_savable_by_anyone()
    {
        var details = await Provider(customerJson: "null").GetPaymentMethodAsync("pm_free", default);

        Assert.Equal(string.Empty, details.OwnerProviderCustomerId);
        Assert.False(details.BelongsTo("cus_mine"));
    }

    [Fact]
    public async Task A_provider_with_no_notion_of_ownership_is_not_refused()
    {
        var details = await new FakePaymentProvider().GetPaymentMethodAsync("pm_fake_visa_4242_1229", default);

        Assert.Null(details.OwnerProviderCustomerId);
        Assert.True(details.BelongsTo("cus_anything"));
    }

    private static StripePaymentProvider Provider(string customerJson) =>
        new(
            PaymentTestSupport.Config(("Stripe:SecretKey", "sk_test_fake")),
            new StripeClient("sk_test_fake", httpClient: new SystemNetHttpClient(new HttpClient(new FakeStripe(customerJson)), 0, null, false)));

    private sealed class FakeStripe(string customerJson) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var json = $$$"""{"id":"pm_1","object":"payment_method","type":"card","customer":{{{customerJson}}},"card":{"brand":"visa","last4":"4242","exp_month":12,"exp_year":2030}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
