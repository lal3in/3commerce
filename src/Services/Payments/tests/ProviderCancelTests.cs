using System.Net;
using System.Text;
using Stripe;
using ThreeCommerce.Payments.Domain;
using ThreeCommerce.Payments.Infrastructure.Providers.Mock;
using ThreeCommerce.Payments.Infrastructure.Providers.Stripe;

namespace ThreeCommerce.Payments.Tests;

/// <summary>
/// The provider side of cancelling a cancelled order's intent (ADR-0076). Stripe is exercised against a fake HTTP handler
/// (sandbox only, no network): a cancellable intent is cancelled under our idempotency key; one Stripe will not cancel
/// (<c>payment_intent_unexpected_state</c>) is read back, so an intent that already succeeded answers AlreadySucceeded
/// (the success path refunds it) instead of failing the consumer. The mock adapters always cancel.
/// </summary>
public class ProviderCancelTests
{
    [Fact]
    public async Task Stripe_cancels_an_open_intent_under_the_given_idempotency_key()
    {
        var stripe = new FakeStripe { CancelStatus = "canceled" };

        var result = await stripe.Provider().CancelAsync("pi_open", "cancel-order-1", default);

        Assert.Equal(PaymentCancelOutcome.Cancelled, result.Outcome);
        var call = Assert.Single(stripe.Calls);
        Assert.Equal((HttpMethod.Post, "/v1/payment_intents/pi_open/cancel", "cancel-order-1"), (call.Method, call.Path, call.IdempotencyKey));
        Assert.Contains("cancellation_reason=abandoned", call.Body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("succeeded", PaymentCancelOutcome.AlreadySucceeded)]
    [InlineData("canceled", PaymentCancelOutcome.Cancelled)]
    [InlineData("processing", PaymentCancelOutcome.NotCancellable)]
    public async Task Stripe_reads_back_an_intent_it_will_not_cancel_instead_of_failing(string status, PaymentCancelOutcome expected)
    {
        var stripe = new FakeStripe { RefuseCancel = true, RetrieveStatus = status };

        var result = await stripe.Provider().CancelAsync("pi_final", "cancel-order-2", default);

        Assert.Equal(expected, result.Outcome);
        Assert.Equal(
            [(HttpMethod.Post, "/v1/payment_intents/pi_final/cancel"), (HttpMethod.Get, "/v1/payment_intents/pi_final")],
            stripe.Calls.Select(c => (c.Method, c.Path)));
    }

    [Fact]
    public async Task Stripe_lets_any_other_error_through_so_the_cancellation_is_retried()
    {
        var stripe = new FakeStripe { FailWith = HttpStatusCode.InternalServerError };

        await Assert.ThrowsAsync<StripeException>(() => stripe.Provider().CancelAsync("pi_down", "cancel-order-3", default));
    }

    [Fact]
    public async Task The_mock_providers_always_cancel()
    {
        Assert.Equal(PaymentCancelOutcome.Cancelled, (await new FakePaymentProvider().CancelAsync("pi_fake_1", "k", default)).Outcome);
        var capture = new NoCapture();
        Assert.Equal(PaymentCancelOutcome.Cancelled, (await new MockEmailPaymentProvider(capture).CancelAsync("pi_fake_1", "k", default)).Outcome);
        Assert.Equal(
            PaymentCancelOutcome.Cancelled,
            (await new SandboxCaptureProvider(new FakePaymentProvider(), capture).CancelAsync("pi_fake_1", "k", default)).Outcome);
    }

    /// <summary>A Stripe API double: answers the cancel and retrieve calls of one intent and records every request.</summary>
    private sealed class FakeStripe : HttpMessageHandler
    {
        public string CancelStatus { get; init; } = "canceled";
        public bool RefuseCancel { get; init; }
        public string RetrieveStatus { get; init; } = "requires_payment_method";
        public HttpStatusCode? FailWith { get; init; }
        public List<(HttpMethod Method, string Path, string? IdempotencyKey, string Body)> Calls { get; } = [];

        public StripePaymentProvider Provider() =>
            new(
                PaymentTestSupport.Config(("Stripe:SecretKey", "sk_test_fake")),
                new StripeClient("sk_test_fake", httpClient: new SystemNetHttpClient(new HttpClient(this), 0, null, false)));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            var key = request.Headers.TryGetValues("Idempotency-Key", out var values) ? values.Single() : null;
            var path = request.RequestUri!.AbsolutePath;
            Calls.Add((request.Method, path, key, body));
            var id = path.Split('/')[3];

            if (FailWith is { } status)
            {
                return Json(status, """{"error":{"type":"api_error","message":"Stripe is down"}}""");
            }

            if (request.Method == HttpMethod.Post && path.EndsWith("/cancel", StringComparison.Ordinal))
            {
                return RefuseCancel
                    ? Json(HttpStatusCode.BadRequest, """{"error":{"type":"invalid_request_error","code":"payment_intent_unexpected_state","message":"You cannot cancel this PaymentIntent because it has a status of succeeded."}}""")
                    : Json(HttpStatusCode.OK, Intent(id, CancelStatus));
            }

            return Json(HttpStatusCode.OK, Intent(id, RetrieveStatus));
        }

        private static string Intent(string id, string status) =>
            $$"""{"id":"{{id}}","object":"payment_intent","amount":5000,"currency":"eur","status":"{{status}}"}""";

        private static HttpResponseMessage Json(HttpStatusCode status, string json) =>
            new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed class NoCapture : IMockPaymentCapture
    {
        public Task CaptureAuthorizeAsync(PaymentRequest request, string paymentIntentId, PaymentMode mode, CancellationToken ct) => Task.CompletedTask;

        public Task CaptureRefundAsync(string providerKey, string paymentIntentId, long amountMinor, string idempotencyKey, PaymentMode mode, CancellationToken ct) =>
            Task.CompletedTask;
    }
}
