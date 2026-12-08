using System.ComponentModel.DataAnnotations;
using MassTransit;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;
using ThreeCommerce.Ordering.Domain;
using ThreeCommerce.Ordering.Infrastructure;

namespace ThreeCommerce.Ordering.Api.Endpoints;

/// <summary>
/// Shipping rates for the current cart (ADR-0080). The parcels and the origins are built HERE, on the server, from the
/// cart's lines — each line's offer names its supplier, whose warehouse it leaves from, and the catalogue's shipping
/// unit says what one unit weighs and measures — and Fulfillment quotes and records them over the bus. The client sends
/// only where the order is going (and may then choose among the rates); an origin or parcel in the body is not even
/// read. Each recorded rate is tied to the cart's contents, so checkout charges it only for the same cart (ADR-0071).
/// </summary>
public static class CartShippingEndpoints
{
    private static readonly RequestTimeout QuoteTimeout = RequestTimeout.After(s: 10);

    public static IEndpointRouteBuilder MapCartShipping(this IEndpointRouteBuilder app)
    {
        app.MapPost("/cart/shipping-quotes", QuoteCart)
            .WithTags("Cart")
            .WithSummary("Quote shipping for the current cart from server-built parcels (ADR-0080)");
        return app;
    }

    /// <summary>
    /// Anonymous and cookie-keyed like the rest of <c>/cart</c>. The storefront is admitted by checkout's own rule
    /// (<see cref="StorefrontContext"/>, ADR-0072) and the cart must be in its currency (ADR-0059); a destination the store
    /// does not ship to is refused (<c>checkoutBlock</c> 6). A cart with no line that ships answers no rates and
    /// <c>requiresShipping = false</c>. Fulfillment not answering in time is 503 (19) — nothing was recorded for the shopper.
    /// </summary>
    private static async Task<Results<Ok<CartShippingQuoteResponse>, ProblemHttpResult>> QuoteCart(
        CartShippingQuoteRequest request,
        HttpContext http,
        CartService carts,
        OrderingDbContext db,
        IRequestClient<QuoteShipping> quotes,
        TimeProvider time,
        IConfiguration config,
        CancellationToken ct)
    {
        var cart = await carts.GetOrCreateAsync(CartEndpoints.UserId(http.User), CartEndpoints.EnsureCartKey(http), ct);
        if (cart.Items.Count == 0)
        {
            return OrderingProblems.CheckoutRefused(CheckoutBlock.CartEmpty, "Cart is empty.");
        }

        var storefront = await StorefrontContext.ResolveAsync(http, request.StorefrontId, db, config, ct);
        if (!storefront.Admitted)
        {
            return OrderingProblems.CheckoutRefused(storefront.Refusal, storefront.Message!);
        }

        var tenantId = storefront.TenantId;
        var storefrontCopy = storefront.Storefront!;
        var storefrontId = storefrontCopy.StorefrontId;
        var currency = cart.Items[0].Currency;
        if (cart.Items.Any(i => !string.Equals(i.Currency, currency, StringComparison.OrdinalIgnoreCase)))
        {
            return OrderingProblems.CheckoutRefused(
                CheckoutBlock.MixedCurrencyCart, "Cart contains items in different currencies; empty it and re-add items.");
        }

        if (CheckoutGate.MismatchedCurrency(cart.Items.Select(i => i.Currency), storefrontCopy) is { } wrongCurrency)
        {
            return OrderingProblems.CheckoutRefused(
                CheckoutBlock.CurrencyMismatch, CheckoutGate.CurrencyMismatchMessage(wrongCurrency, storefrontCopy.Currency));
        }

        var destination = request.Destination;
        var shipToCountry = destination.Country.Trim().ToUpperInvariant();
        if (storefrontCopy.ShipToCountries.Count > 0 && !storefrontCopy.ShipToCountries.Contains(shipToCountry))
        {
            return OrderingProblems.CheckoutRefused(
                CheckoutBlock.ShipToNotServed, $"This storefront does not ship to {shipToCountry}.",
                new Dictionary<string, object?> { ["shipToCountry"] = shipToCountry });
        }

        // Each line's offer, resolved exactly as checkout resolves it (approval-gated, this store + currency): it decides
        // whether the line ships and which supplier's warehouse it leaves from.
        var now = time.GetUtcNow();
        var productIds = cart.Items.Select(i => i.ProductId).Distinct().ToList();
        var offerCopies = await db.OfferCopies.AsNoTracking()
            .Where(o => o.TenantId == tenantId && productIds.Contains(o.ProductId))
            .ToListAsync(ct);
        var offerSupplierIds = offerCopies.Select(o => o.SupplierId).Distinct().ToList();
        var approvedSupplierIds = (await db.SupplierApprovalCopies.AsNoTracking()
            .Where(s => s.Approved && offerSupplierIds.Contains(s.SupplierId))
            .Select(s => s.SupplierId)
            .ToListAsync(ct)).ToHashSet();
        var shippingPolicy = await db.ProductTypeShippingPolicyCopies.AsNoTracking()
            .FirstOrDefaultAsync(p => p.TenantId == tenantId, ct);

        // The shipping unit of every line: its variant's, or — for a single-SKU line — the product's only variant's.
        var variants = await db.ProductVariantCopies.AsNoTracking()
            .Where(v => productIds.Contains(v.ProductId))
            .ToListAsync(ct);

        var lines = cart.Items
            .Select(item => (item, offer: OfferResolution.ResolveLineOffer(
                offerCopies, tenantId, item.ProductId, item.VariantId, storefrontId, item.Currency, now, approvedSupplierIds)))
            .Where(x => CartShipping.LineRequiresShipping(x.offer, shippingPolicy))
            .Select(x => new ShipmentPlan.Line(
                x.item.ProductId, x.item.VariantId is { } v && v != Guid.Empty ? v : null, x.item.Quantity, x.offer,
                ShippingUnit(x.item, variants)))
            .ToList();
        if (lines.Count == 0)
        {
            return TypedResults.Ok(new CartShippingQuoteResponse([], null, RequiresShipping: false, []));
        }

        var supplierIds = lines.Where(l => l.Offer is not null).Select(l => l.Offer!.SupplierId).Distinct().ToList();
        var warehouses = await db.SupplierWarehouseCopies.AsNoTracking()
            .Where(w => w.TenantId == tenantId && supplierIds.Contains(w.SupplierId))
            .ToDictionaryAsync(w => w.SupplierId, ct);

        var message = new QuoteShipping(
            tenantId, storefrontId,
            new ShippingAddressContract(destination.Name.Trim(), destination.Line1.Trim(), destination.City.Trim(), destination.Postcode.Trim(), shipToCountry),
            currency.ToUpperInvariant(),
            ShippingCartSignature.Of(cart.Items),
            ShipmentPlan.Groups(lines, warehouses),
            string.IsNullOrWhiteSpace(request.Service) ? null : request.Service.Trim());

        ShippingQuotesResult result;
        try
        {
            result = (await quotes.GetResponse<ShippingQuotesResult>(message, ct, QuoteTimeout)).Message;
        }
        catch (RequestTimeoutException)
        {
            return OrderingProblems.CheckoutRefused(CheckoutBlock.ShippingUnavailable, "Shipping service unavailable; please retry.");
        }

        return TypedResults.Ok(new CartShippingQuoteResponse(
            result.Rates.Select(r => new CartShippingRateDto(
                r.Carrier, r.Service, r.ServiceName, r.AmountMinor, r.Currency, r.EstimatedDays, r.QuoteId)).ToList(),
            result.ExpiresAt,
            RequiresShipping: true,
            result.Shipments.Select(s => new CartShipmentDto(
                s.OriginCountry, s.OriginPostcode, s.WeightGrams, s.LengthMm, s.WidthMm, s.HeightMm)).ToList()));
    }

    private static ProductVariantCopy? ShippingUnit(CartItem item, IReadOnlyList<ProductVariantCopy> variants)
    {
        if (item.VariantId is { } variantId && variantId != Guid.Empty)
        {
            return variants.FirstOrDefault(v => v.VariantId == variantId && v.ProductId == item.ProductId);
        }

        var ofProduct = variants.Where(v => v.ProductId == item.ProductId).Take(2).ToList();
        return ofProduct.Count == 1 ? ofProduct[0] : null;
    }
}

/// <summary>Where the order is going. No origin and no parcel: the server builds those from the cart (ADR-0080).</summary>
public record CartShippingDestination(
    [property: Required, StringLength(200)] string Name,
    [property: Required, StringLength(200)] string Line1,
    [property: Required, StringLength(120)] string City,
    [property: Required, StringLength(32)] string Postcode,
    [property: Required, StringLength(2, MinimumLength = 2)] string Country);

/// <summary>
/// <c>StorefrontId</c> is only a hint (used when the gateway resolved no store, ADR-0072); <c>Service</c> narrows the
/// quote to one carrier service.
/// </summary>
public record CartShippingQuoteRequest(
    [property: Required] CartShippingDestination Destination, Guid? StorefrontId = null,
    [property: StringLength(64)] string? Service = null);

/// <summary>A recorded rate: checkout is sent <c>QuoteId</c>, never the amount (ADR-0071).</summary>
public record CartShippingRateDto(
    string Carrier, string Service, string ServiceName, long AmountMinor, string Currency, int EstimatedDays, Guid QuoteId);

/// <summary>The parcel one origin was packed into (grams / millimetres) — what the rates priced.</summary>
public record CartShipmentDto(string OriginCountry, string OriginPostcode, int WeightGrams, int LengthMm, int WidthMm, int HeightMm);

public record CartShippingQuoteResponse(
    IReadOnlyList<CartShippingRateDto> Rates, DateTimeOffset? ExpiresAt, bool RequiresShipping, IReadOnlyList<CartShipmentDto> Shipments);
