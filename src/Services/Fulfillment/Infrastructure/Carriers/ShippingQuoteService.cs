using ThreeCommerce.Fulfillment.Domain.Carriers;

namespace ThreeCommerce.Fulfillment.Infrastructure.Carriers;

/// <summary>
/// Produces shipping rates for a tenant/storefront (mt4_4): resolves the configured default carrier
/// (mt4_3) and asks its rate adapter. Falls back to the keyless Fake so a quote always returns in
/// dev/CI even before a real carrier is configured.
/// </summary>
public sealed class ShippingQuoteService(
    CarrierService carriers, CarrierRegistry registry, FakeCarrierProvider fake, ParcelResolver parcels, TimeProvider clock)
{
    public async Task<IReadOnlyList<CarrierRate>> QuoteAsync(
        Guid tenantId, Guid? storefrontId, RateRequest request, CancellationToken ct)
    {
        // Default-parcel fallback (mt4_11): a missing/unmapped parcel still quotes.
        request = request with { Parcel = parcels.Resolve(request.Parcel) };

        // Carriers are per-storefront; with no storefront there is no configured carrier → Fake fallback.
        var integration = storefrontId is { } sid ? await carriers.ResolveDefaultAsync(tenantId, sid, ct) : null;
        var provider = integration is null ? null : registry.Rates(integration.Carrier);
        provider ??= fake;

        var rates = await provider.GetRatesAsync(request, ct);
        // Fallback (mt4_6): if the configured carrier can't quote this request, use the Fake so a
        // quote always returns rather than blocking checkout.
        if (rates.Count == 0 && provider != fake)
        {
            rates = await fake.GetRatesAsync(request, ct);
        }

        return rates;
    }

    /// <summary>
    /// Revalidate a selected quote before payment (mt4_6): re-quote and compare. A quote past its
    /// expiry is rejected without re-quoting; a vanished service is Unavailable; a changed amount is
    /// PriceChanged (with the current rate) so checkout can re-confirm.
    /// </summary>
    public async Task<RevalidationResult> RevalidateAsync(
        Guid tenantId, Guid? storefrontId, RateRequest request, string selectedService,
        long expectedAmountMinor, DateTimeOffset expiresAt, CancellationToken ct)
    {
        if (clock.GetUtcNow() > expiresAt)
        {
            return new RevalidationResult(QuoteRevalidation.Expired, null);
        }

        var rates = await QuoteAsync(tenantId, storefrontId, request with { Service = selectedService }, ct);
        var rate = rates.FirstOrDefault(r => r.Service == selectedService);
        if (rate is null)
        {
            return new RevalidationResult(QuoteRevalidation.Unavailable, null);
        }

        return rate.AmountMinor == expectedAmountMinor
            ? new RevalidationResult(QuoteRevalidation.Valid, rate)
            : new RevalidationResult(QuoteRevalidation.PriceChanged, rate);
    }

    /// <summary>
    /// Quote a cart from its server-built shipment groups (ADR-0080): each group is packed into one parcel
    /// (<see cref="ParcelPacking"/>, unknown dimensions = the default parcel) and quoted from its origin (null = the
    /// configured default origin). A service is offered only when EVERY group can ship it in the same currency; its
    /// amount is the sum over the groups and its estimate the slowest group's. Returns the offered rates and the parcels.
    /// </summary>
    public async Task<CartQuote> QuoteShipmentsAsync(
        Guid tenantId, Guid storefrontId, ShipAddress destination, string? currency, string? service,
        IReadOnlyList<(string OriginKey, ShipAddress? Origin, IReadOnlyList<ParcelPacking.Unit> Units)> groups, CancellationToken ct)
    {
        var shipments = new List<PackedGroup>();
        List<CarrierRate>? combined = null;
        foreach (var group in groups)
        {
            var origin = group.Origin ?? parcels.DefaultOrigin;
            var parcel = ParcelPacking.Pack(group.Units, parcels.Default);
            shipments.Add(new PackedGroup(group.OriginKey, origin, parcel));
            var rates = await QuoteAsync(tenantId, storefrontId, new RateRequest(origin, destination, parcel, service, currency), ct);
            combined = combined is null
                ? rates.ToList()
                : combined
                    .Select(sum => rates.FirstOrDefault(r => r.Service == sum.Service
                            && string.Equals(r.Currency, sum.Currency, StringComparison.OrdinalIgnoreCase)) is { } rate
                        ? sum with { AmountMinor = sum.AmountMinor + rate.AmountMinor, EstimatedDays = Math.Max(sum.EstimatedDays, rate.EstimatedDays) }
                        : null)
                    .Where(r => r is not null)
                    .Select(r => r!)
                    .ToList();
        }

        return new CartQuote(combined ?? [], shipments);
    }

    /// <summary>Quote each shipment group of an order independently (mt4_5) — one order, multiple shipments.</summary>
    public async Task<IReadOnlyList<GroupQuote>> QuoteGroupsAsync(
        Guid tenantId, Guid? storefrontId, ShipAddress destination,
        IReadOnlyList<(string SourceKey, ShipAddress Origin, Parcel Parcel)> groups, CancellationToken ct)
    {
        var result = new List<GroupQuote>();
        foreach (var group in groups)
        {
            var rates = await QuoteAsync(tenantId, storefrontId, new RateRequest(group.Origin, destination, group.Parcel), ct);
            result.Add(new GroupQuote(group.SourceKey, rates));
        }

        return result;
    }
}

/// <summary>Shipping options for one shipment group (mt4_5). The customer selects one per group.</summary>
public sealed record GroupQuote(string SourceKey, IReadOnlyList<CarrierRate> Rates);

/// <summary>A cart's combined rates and the parcel each origin group was packed into (ADR-0080).</summary>
public sealed record CartQuote(IReadOnlyList<CarrierRate> Rates, IReadOnlyList<PackedGroup> Shipments);

/// <summary>One origin group's packed parcel.</summary>
public sealed record PackedGroup(string OriginKey, ShipAddress Origin, Parcel Parcel);

public enum QuoteRevalidation { Valid, Expired, PriceChanged, Unavailable }

/// <summary>Outcome of revalidating a selected quote before payment (mt4_6).</summary>
public sealed record RevalidationResult(QuoteRevalidation Outcome, CarrierRate? CurrentRate);
