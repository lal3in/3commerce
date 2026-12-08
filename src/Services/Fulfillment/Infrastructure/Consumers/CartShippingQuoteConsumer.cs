using MassTransit;
using Microsoft.Extensions.Configuration;
using ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;
using ThreeCommerce.Fulfillment.Domain.Carriers;
using ThreeCommerce.Fulfillment.Infrastructure.Carriers;

namespace ThreeCommerce.Fulfillment.Infrastructure.Consumers;

/// <summary>
/// Answers Ordering's <see cref="QuoteShipping"/> (ADR-0080): packs each server-built origin group into a parcel, quotes
/// it, and RECORDS every offered rate with the cart's signature (ADR-0071), so checkout can charge exactly that rate for
/// exactly that cart. A redelivery records a fresh set of rows — harmless: only the ids in the answer are ever selected,
/// and unused rows are pruned a day after they expire.
/// </summary>
public sealed class CartShippingQuoteConsumer(
    ShippingQuoteService quotes, ShippingQuoteStore store, IConfiguration config, TimeProvider clock)
    : IConsumer<QuoteShipping>
{
    public async Task Consume(ConsumeContext<QuoteShipping> context)
    {
        var request = context.Message;
        var destination = ToAddress(request.Destination);
        var groups = request.Groups
            .Select(g => (
                g.OriginKey,
                g.Origin is null ? null : ToAddress(g.Origin),
                (IReadOnlyList<ParcelPacking.Unit>)g.Items
                    .Select(i => new ParcelPacking.Unit(i.Quantity, i.WeightGrams, i.LengthMm, i.WidthMm, i.HeightMm))
                    .ToList()))
            .ToList();

        var quote = await quotes.QuoteShipmentsAsync(
            request.TenantId, request.StorefrontId, destination, request.Currency, request.Service, groups, context.CancellationToken);
        var expiresAt = clock.GetUtcNow().AddMinutes(QuoteTtlMinutes(config));
        var weight = (int)Math.Min(int.MaxValue, quote.Shipments.Sum(s => (long)s.Parcel.WeightGrams));
        var recorded = await store.RecordAsync(
            request.TenantId, request.StorefrontId, destination, quote.Rates, expiresAt, request.CartSignature, weight,
            context.CancellationToken);

        await context.RespondAsync(new ShippingQuotesResult(
            recorded.Select(q => new RecordedShippingRate(
                q.Id, q.Carrier.ToString(), q.Service, q.ServiceName, q.AmountMinor, q.Currency, q.EstimatedDays)).ToList(),
            expiresAt,
            quote.Shipments.Select(s => new PackedShipment(
                s.OriginKey, s.Origin.Country, s.Origin.Postcode,
                s.Parcel.WeightGrams, s.Parcel.LengthMm, s.Parcel.WidthMm, s.Parcel.HeightMm)).ToList()));
    }

    /// <summary>How long a quote stays chargeable: <c>Shipping:QuoteTtlMinutes</c>, default 30.</summary>
    public static int QuoteTtlMinutes(IConfiguration config) =>
        int.TryParse(config["Shipping:QuoteTtlMinutes"], out var ttl) && ttl > 0 ? ttl : 30;

    private static ShipAddress ToAddress(ShippingAddressContract a) =>
        new(a.Name, a.Line1, a.City, a.Postcode, a.Country.Trim().ToUpperInvariant());
}
