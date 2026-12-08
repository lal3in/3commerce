using MassTransit;
using ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;
using ThreeCommerce.Fulfillment.Infrastructure.Carriers;

namespace ThreeCommerce.Fulfillment.Infrastructure.Consumers;

/// <summary>
/// Answers checkout's <see cref="ResolveShippingQuote"/> (ADR-0071) with the quote exactly as Fulfillment recorded it.
/// Read-only, so redelivery is harmless. Judging whether the quote fits the order (storefront, currency, destination,
/// expiry) is checkout's job: this only reports what was quoted, and "not found" for another tenant's quote.
/// </summary>
public sealed class ShippingQuoteResolutionConsumer(ShippingQuoteStore quotes) : IConsumer<ResolveShippingQuote>
{
    public async Task Consume(ConsumeContext<ResolveShippingQuote> context)
    {
        var request = context.Message;
        var quote = await quotes.FindAsync(request.QuoteId, request.TenantId, context.CancellationToken);
        await context.RespondAsync(quote is null
            ? new ShippingQuoteResolution(request.QuoteId, Found: false)
            : new ShippingQuoteResolution(
                quote.Id, Found: true, quote.StorefrontId, quote.Carrier.ToString(), quote.Service, quote.ServiceName,
                quote.AmountMinor, quote.Currency, quote.DestinationCountry, quote.DestinationPostcode, quote.ExpiresAt,
                quote.CartSignature));
    }
}
