using System.Net;
using System.Text;
using Stripe;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Domain.Ledger;
using ThreeCommerce.Payments.Infrastructure.Providers.Stripe;

namespace ThreeCommerce.Payments.Tests;

/// <summary>
/// Processing fees (audit money F24). Stripe's success webhook carries no fee — it lives on the charge's balance
/// transaction — so the adapter reads it back with the transaction expanded; the sale books it once (Dr fees / Cr cash)
/// and a refund never reverses it (Stripe keeps the fee on a refunded payment).
/// </summary>
public class ProcessingFeeTests
{
    private static long Debits(JournalEntry e, string account) => e.Lines.Where(l => l.AccountCode == account).Sum(l => l.DebitMinor);

    private static long Credits(JournalEntry e, string account) => e.Lines.Where(l => l.AccountCode == account).Sum(l => l.CreditMinor);

    [Fact]
    public async Task Stripe_reads_the_fee_from_the_latest_charges_balance_transaction()
    {
        var handler = new FakeStripe(fee: 175);
        var provider = new StripePaymentProvider(
            PaymentTestSupport.Config(("Stripe:SecretKey", "sk_test_fake")),
            new StripeClient("sk_test_fake", httpClient: new SystemNetHttpClient(new HttpClient(handler), 0, null, false)));

        var fee = await ((IProcessingFeeProvider)provider).GetProcessingFeeAsync("pi_fee", default);

        Assert.Equal(175, fee);
        Assert.Equal("/v1/payment_intents/pi_fee", handler.Path);
        Assert.Contains("latest_charge.balance_transaction", Uri.UnescapeDataString(handler.Query), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_balance_transaction_is_an_error_not_a_zero_fee()
    {
        var provider = new StripePaymentProvider(
            PaymentTestSupport.Config(("Stripe:SecretKey", "sk_test_fake")),
            new StripeClient("sk_test_fake", httpClient: new SystemNetHttpClient(new HttpClient(new FakeStripe(fee: null)), 0, null, false)));

        await Assert.ThrowsAsync<InvalidOperationException>(() => provider.GetProcessingFeeAsync("pi_nofee", default));
    }

    [Fact]
    public void The_sale_books_the_fee_once_balanced_and_a_refund_does_not_reverse_it()
    {
        var orderId = Guid.CreateVersion7();
        var sale = Ledger.Sale(orderId, 10000, 900, 175, "AUD", DateTimeOffset.UtcNow, PaymentMethodKind.Card, "stripe");

        Assert.Equal(175, Debits(sale, Accounts.FeesFor("stripe")));
        Assert.Equal(10000, Debits(sale, Accounts.CashFor("stripe")));
        Assert.Equal(175, Credits(sale, Accounts.CashFor("stripe"))); // cash nets the fee: Dr gross, Cr fee
        Assert.Equal(sale.Lines.Sum(l => l.DebitMinor), sale.Lines.Sum(l => l.CreditMinor));

        var refund = Ledger.Refund(Guid.CreateVersion7(), orderId, 10000, 900, "AUD", DateTimeOffset.UtcNow, PaymentMethodKind.Card, "stripe");
        Assert.Equal(0, Debits(refund, Accounts.FeesFor("stripe")) + Credits(refund, Accounts.FeesFor("stripe")));
        Assert.Equal(refund.Lines.Sum(l => l.DebitMinor), refund.Lines.Sum(l => l.CreditMinor));
    }

    private sealed class FakeStripe(long? fee) : HttpMessageHandler
    {
        public string Path { get; private set; } = "";
        public string Query { get; private set; } = "";

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Path = request.RequestUri!.AbsolutePath;
            Query = request.RequestUri.Query;
            var charge = fee is { } f
                ? $$$"""{"id":"ch_1","object":"charge","balance_transaction":{"id":"txn_1","object":"balance_transaction","fee":{{{f}}},"amount":5000,"currency":"aud"}}"""
                : """{"id":"ch_1","object":"charge","balance_transaction":null}""";
            var json = $$"""{"id":"pi_fee","object":"payment_intent","amount":5000,"currency":"aud","status":"succeeded","latest_charge":{{charge}}}""";
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") });
        }
    }
}
