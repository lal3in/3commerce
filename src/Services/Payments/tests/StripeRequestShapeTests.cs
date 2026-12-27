using System.Net;
using System.Text;
using Stripe;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Infrastructure.Providers.Stripe;

namespace ThreeCommerce.Payments.Tests;

/// <summary>
/// What the Stripe adapter puts on the wire (audit E17, ADR-0107). Stripe.net 51 replaced <c>Emptyable</c> with a
/// SetTracker, under which assigning <c>null</c> to a nullable option can SEND it as an empty value ("unset") rather
/// than omit it. The adapter assigns null for absent values (a guest has no customer, a new card no saved method), so
/// this pins the form bodies: an absent value is never sent, a present one is; and the direct-debit mandate setup
/// still restricts the SetupIntent to the scheme's one bank-debit type (the field Stripe.net 53 renamed).
/// </summary>
public class StripeRequestShapeTests
{
    [Fact]
    public async Task A_guest_card_payment_sends_no_customer_method_or_future_usage()
    {
        var stripe = new FakeStripe();

        await stripe.Provider().AuthorizeAsync(Request(), default);

        var form = Form(Assert.Single(stripe.Calls).Body);
        Assert.Equal(("5000", "eur", "true"), (form["amount"], form["currency"], form["automatic_payment_methods[enabled]"]));
        Assert.False(form.ContainsKey("customer"));
        Assert.False(form.ContainsKey("payment_method"));
        Assert.False(form.ContainsKey("setup_future_usage"));
        Assert.True(form.ContainsKey("metadata[order_id]"));
    }

    [Fact]
    public async Task A_saved_card_charge_sends_the_customer_and_method_and_no_automatic_methods()
    {
        var stripe = new FakeStripe();

        await stripe.Provider().AuthorizeAsync(Request() with { ProviderCustomerId = "cus_1", ProviderPaymentMethodId = "pm_1" }, default);

        var form = Form(Assert.Single(stripe.Calls).Body);
        Assert.Equal(("cus_1", "pm_1", "true", "true"), (form["customer"], form["payment_method"], form["confirm"], form["off_session"]));
        Assert.DoesNotContain(form.Keys, k => k.StartsWith("automatic_payment_methods", StringComparison.Ordinal));
        Assert.False(form.ContainsKey("setup_future_usage"));
    }

    [Fact]
    public async Task Saving_the_card_for_later_sends_off_session_future_usage()
    {
        var stripe = new FakeStripe();

        await stripe.Provider().AuthorizeAsync(Request() with { ProviderCustomerId = "cus_1", SetupFutureUsage = true }, default);

        Assert.Equal("off_session", Form(Assert.Single(stripe.Calls).Body)["setup_future_usage"]);
    }

    [Theory]
    [InlineData(DirectDebitScheme.Becs, "au_becs_debit")]
    [InlineData(DirectDebitScheme.Sepa, "sepa_debit")]
    public async Task A_mandate_setup_is_restricted_to_the_schemes_bank_debit_type(DirectDebitScheme scheme, string type)
    {
        var stripe = new FakeStripe();

        await stripe.Provider().CreateMandateSetupAsync("cus_1", scheme, "AUD", default);

        var call = Assert.Single(stripe.Calls);
        Assert.Equal("/v1/setup_intents", call.Path);
        var form = Form(call.Body);
        Assert.Equal(("cus_1", "off_session"), (form["customer"], form["usage"]));
        Assert.Equal([type], form.Where(p => p.Key.EndsWith("payment_method_types[0]", StringComparison.Ordinal)).Select(p => p.Value));
        Assert.DoesNotContain(form.Keys, k => k.StartsWith("automatic_payment_methods", StringComparison.Ordinal));
    }

    private static PaymentRequest Request() => new(
        Guid.CreateVersion7(), 5_000, "EUR", "order-1-attempt-1", PaymentMethodKind.Card, PaymentTestSupport.Account(PaymentProviderMode.Test));

    private static Dictionary<string, string> Form(string body) =>
        body.Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(pair => pair.Split('=', 2))
            .ToDictionary(p => WebUtility.UrlDecode(p[0]), p => p.Length > 1 ? WebUtility.UrlDecode(p[1]) : string.Empty);

    /// <summary>A Stripe API double that records every request and answers with a minimal intent of the right kind.</summary>
    private sealed class FakeStripe : HttpMessageHandler
    {
        public List<(HttpMethod Method, string Path, string Body)> Calls { get; } = [];

        public StripePaymentProvider Provider() =>
            new(
                PaymentTestSupport.Config(("Stripe:SecretKey", "sk_test_fake")),
                new StripeClient("sk_test_fake", httpClient: new SystemNetHttpClient(new HttpClient(this), 0, null, false)));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add((request.Method, path, body));
            var json = path.StartsWith("/v1/setup_intents", StringComparison.Ordinal)
                ? """{"id":"seti_1","object":"setup_intent","client_secret":"seti_1_secret","status":"requires_payment_method"}"""
                : """{"id":"pi_1","object":"payment_intent","amount":5000,"currency":"eur","client_secret":"pi_1_secret","status":"requires_payment_method"}""";
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        }
    }
}
