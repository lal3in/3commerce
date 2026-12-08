using ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;
using ThreeCommerce.BuildingBlocks.Contracts.Reference;

namespace ThreeCommerce.Ordering.Domain;

/// <summary>
/// Where checkout's shipping charge comes from (ADR-0071). Never from the client: either a quote Fulfillment recorded
/// (<see cref="JudgeQuote"/>), or — when the shopper selected none — this storefront currency's flat fallback
/// (<see cref="FlatFallbackMinor"/>).
/// </summary>
public static class ShippingCharge
{
    /// <summary>
    /// The flat fallback per currency, in MAJOR units, so each converts with its own ISO 4217 exponent (ADR-0071):
    /// 4.99 is 499 cents, but ¥500 is 500 and KD 1.500 is 1500 fils — never "499 of whatever the cart is in".
    /// Covers the platform's seeded currencies; a deployment overrides or extends it (<see cref="FlatFallbackMinor"/>).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, decimal> DefaultFlatFallbackMajor =
        new Dictionary<string, decimal>(StringComparer.OrdinalIgnoreCase)
        {
            ["AUD"] = 4.99m,
            ["CAD"] = 4.99m,
            ["EUR"] = 4.99m,
            ["GBP"] = 4.99m,
            ["USD"] = 4.99m,
            ["CNY"] = 35m,
            ["JPY"] = 500m,
            ["KWD"] = 1.5m,
        };

    /// <summary>The configuration key (under <c>Shipping:FlatFallback</c>) for currencies with no entry of their own.</summary>
    public const string DefaultKey = "Default";

    /// <summary>
    /// The flat fallback for <paramref name="currency"/> in its minor units, or null when the currency has none — checkout
    /// then requires a quoted rate instead of guessing an amount. Resolution: the deployment's own entry for the currency
    /// (<c>Shipping:FlatFallback:&lt;ISO&gt;</c>, major units; a null entry — configured as <c>off</c> — disables the
    /// fallback for that currency), else <see cref="DefaultFlatFallbackMajor"/>, else the deployment's opt-in
    /// <c>Shipping:FlatFallback:Default</c> (major units, converted with the currency's own exponent). Unset by default:
    /// an unlisted currency fails closed.
    /// </summary>
    public static long? FlatFallbackMinor(string currency, IReadOnlyDictionary<string, decimal?>? overridesMajor = null)
    {
        var code = (currency ?? string.Empty).Trim().ToUpperInvariant();
        if (overridesMajor is not null && overridesMajor.TryGetValue(code, out var configured))
        {
            return configured is { } major ? Money.ToMinor(major, code) : null;
        }

        if (DefaultFlatFallbackMajor.TryGetValue(code, out var builtIn))
        {
            return Money.ToMinor(builtIn, code);
        }

        return overridesMajor is not null && overridesMajor.TryGetValue(DefaultKey, out var fallback) && fallback is { } any
            ? Money.ToMinor(any, code)
            : null;
    }

    /// <summary>
    /// Whether the quote Fulfillment reported may be charged on this order, and if not, why (ADR-0071). The quote must
    /// exist for this tenant, have been asked for THIS storefront (a second storefront sharing the currency may run a
    /// different carrier), be for the order's ship-to country and postcode (the destination is what was priced), be
    /// unexpired, and be in the cart's currency — a rate in another currency is refused, never converted. It must also
    /// have been quoted for THIS cart's contents (ADR-0080, <paramref name="cartSignature"/> =
    /// <see cref="ShippingCartSignature"/>): the parcel it priced was built from the cart's lines, so a quote taken for
    /// fewer or lighter units — or one recorded with no cart at all — is refused.
    /// </summary>
    public static (CheckoutBlock Block, string? Detail) JudgeQuote(
        ShippingQuoteResolution quote, Guid storefrontId, string cartCurrency, string shipToCountry, string shipToPostcode,
        string cartSignature, DateTimeOffset now)
    {
        if (!quote.Found || quote.StorefrontId != storefrontId)
        {
            return (CheckoutBlock.InvalidShippingSelection, "The selected shipping rate is not known for this storefront; refresh shipping options.");
        }

        if (!string.Equals(quote.DestinationCountry, shipToCountry.Trim(), StringComparison.OrdinalIgnoreCase)
            || !string.Equals(NormalizePostcode(quote.DestinationPostcode), NormalizePostcode(shipToPostcode), StringComparison.OrdinalIgnoreCase))
        {
            return (CheckoutBlock.InvalidShippingSelection, "The shipping address changed since the rate was quoted; refresh shipping options.");
        }

        if (quote.CartSignature is null || !string.Equals(quote.CartSignature, cartSignature, StringComparison.Ordinal))
        {
            return (CheckoutBlock.ShippingQuoteCartChanged, "Your cart changed since shipping was quoted; get shipping rates again.");
        }

        if (quote.ExpiresAt <= now)
        {
            return (CheckoutBlock.ShippingQuoteExpired, "Selected shipping quote has expired; refresh shipping options.");
        }

        if (!string.Equals(quote.Currency, cartCurrency, StringComparison.OrdinalIgnoreCase))
        {
            return (CheckoutBlock.ShippingQuoteCurrencyMismatch,
                $"The selected shipping rate is in {quote.Currency}, but this order is in {cartCurrency.ToUpperInvariant()}; choose a rate in {cartCurrency.ToUpperInvariant()}.");
        }

        return quote.AmountMinor < 0
            ? (CheckoutBlock.InvalidShippingSelection, "The selected shipping rate is invalid; refresh shipping options.")
            : (CheckoutBlock.None, null);
    }

    private static string NormalizePostcode(string? postcode) =>
        new((postcode ?? string.Empty).Where(c => !char.IsWhiteSpace(c)).ToArray());
}
