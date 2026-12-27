using Microsoft.AspNetCore.Mvc.Testing;
using ThreeCommerce.BuildingBlocks.Infrastructure.Auth;

namespace ThreeCommerce.IntegrationTests;

/// <summary>
/// An <see cref="HttpClient"/> that carries a FRESHLY minted internal-claims JWT on every request, as the gateway does
/// (it mints one per proxied request, valid 5 minutes). A test that mints the header once and reuses the client fails
/// with <c>401</c> as soon as its run outlives the token — which happens under load in the full integration lane, never
/// alone (audit E15: <c>ReadinessOutboxOrderingTests</c>, <c>CheckoutOfferGateParityTests</c>). Use this for any client
/// a test keeps across many calls or long waits.
/// </summary>
public static class FreshClaimsClient
{
    public static HttpClient Create<TEntryPoint>(WebApplicationFactory<TEntryPoint> host, Func<string> mint)
        where TEntryPoint : class =>
        host.CreateDefaultClient(new MintPerRequest(mint));

    private sealed class MintPerRequest(Func<string> mint) : DelegatingHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Headers.Remove(InternalClaimsAuth.HeaderName);
            request.Headers.Add(InternalClaimsAuth.HeaderName, mint());
            return base.SendAsync(request, cancellationToken);
        }
    }
}
