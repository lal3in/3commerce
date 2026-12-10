using Microsoft.AspNetCore.Http.HttpResults;
using ThreeCommerce.Ordering.Domain;

namespace ThreeCommerce.Ordering.Api.Endpoints;

/// <summary>
/// The ONE place cart and checkout refusals are shaped (AGENTS.md "Error Handling", api.md §4): every
/// refusal is RFC 9457 <c>application/problem+json</c> with a stable <c>title</c> per code, the shopper-facing
/// sentence as <c>detail</c>, and a numeric machine-readable extension — <c>checkoutBlock</c>
/// (<see cref="CheckoutBlock"/>, ADR-0059's pattern) for checkout, <c>cartRefusal</c> (<see cref="CartRefusal"/>)
/// for cart mutations — so a client branches on the code and never parses text. The shared
/// <c>AddApiProblemDetails</c> customizer adds the <c>traceId</c>.
/// </summary>
public static class OrderingProblems
{
    /// <summary>
    /// A refused checkout. Status comes from the code: 400, except 409 for price drift / a cart already being checked out /
    /// a closed checkout / too little stock, 402 for an unauthorized payment, and 503 when Payments or Fulfillment did not
    /// answer.
    /// </summary>
    public static ProblemHttpResult CheckoutRefused(
        CheckoutBlock block, string detail, IReadOnlyDictionary<string, object?>? extensions = null)
    {
        var all = new Dictionary<string, object?> { ["checkoutBlock"] = (int)block };
        if (extensions is not null)
        {
            foreach (var (key, value) in extensions)
            {
                all[key] = value;
            }
        }

        return TypedResults.Problem(detail: detail, statusCode: StatusFor(block), title: TitleFor(block), extensions: all);
    }

    /// <summary>A refused cart mutation (404 for an unknown product/variant/line or an unpriced currency, 409 for a currency conflict).</summary>
    public static ProblemHttpResult CartRefused(CartRefusal refusal, string detail) =>
        TypedResults.Problem(
            detail: detail,
            statusCode: StatusFor(refusal),
            title: TitleFor(refusal),
            extensions: new Dictionary<string, object?> { ["cartRefusal"] = (int)refusal });

    public static int StatusFor(CheckoutBlock block) => block switch
    {
        CheckoutBlock.PricesChanged or CheckoutBlock.CheckoutInProgress or CheckoutBlock.CheckoutClosed
            or CheckoutBlock.OutOfStock => StatusCodes.Status409Conflict,
        CheckoutBlock.PaymentNotAuthorized => StatusCodes.Status402PaymentRequired,
        CheckoutBlock.StorefrontAccessRequired => StatusCodes.Status403Forbidden,
        CheckoutBlock.PaymentUnavailable or CheckoutBlock.ShippingUnavailable
            or CheckoutBlock.StockUnavailable => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status400BadRequest,
    };

    /// <summary>The stable title per code — RFC 9457: the same for every occurrence of a problem type.</summary>
    public static string TitleFor(CheckoutBlock block) => block switch
    {
        // Unchanged since #282 (ADR-0059): both storefront gates share it.
        CheckoutBlock.CurrencyMismatch or CheckoutBlock.SupplyUnavailable => "This cart cannot be checked out on this storefront.",
        CheckoutBlock.CartEmpty => "The cart is empty.",
        CheckoutBlock.StorefrontRequired => "A storefront is required to check out.",
        CheckoutBlock.MixedCurrencyCart => "The cart contains more than one currency.",
        CheckoutBlock.ShipToNotServed => "This storefront does not ship to the destination.",
        CheckoutBlock.CollectNotEligible => "Collect at warehouse is not available for this cart.",
        CheckoutBlock.InvalidShippingSelection => "The selected shipping option is invalid.",
        CheckoutBlock.ShippingQuoteExpired => "The selected shipping quote has expired.",
        CheckoutBlock.CouponRefused => "The coupon code cannot be applied.",
        CheckoutBlock.StorefrontNotOpen => "This storefront is not open for orders.",
        CheckoutBlock.SubscriptionRequiresMember => "A subscription requires a signed-in member.",
        CheckoutBlock.SubscriptionRequiresVerifiedEmail => "A subscription requires a verified email address.",
        CheckoutBlock.SubscriptionRequiresSavedPaymentMethod => "A subscription requires a saved payment method.",
        CheckoutBlock.PricesChanged => "Prices changed since the cart was priced.",
        CheckoutBlock.PaymentUnavailable => "The payment service is unavailable.",
        CheckoutBlock.InvalidBuyerIdentity => "The business purchase details are invalid.",
        CheckoutBlock.ShippingQuoteCurrencyMismatch => "The selected shipping rate is in another currency.",
        CheckoutBlock.ShippingUnavailable => "The shipping service is unavailable.",
        CheckoutBlock.ShippingRateRequired => "A shipping rate must be selected.",
        CheckoutBlock.UnknownStorefront => "This storefront is not available.",
        CheckoutBlock.InvalidIdempotencyKey => "The Idempotency-Key header is invalid.",
        CheckoutBlock.CheckoutInProgress => "This cart is already being checked out.",
        CheckoutBlock.CheckoutClosed => "This checkout is closed.",
        CheckoutBlock.PaymentNotAuthorized => "The payment was not authorized.",
        CheckoutBlock.OutOfStock => "Not enough stock for this cart.",
        CheckoutBlock.StockUnavailable => "The stock service is unavailable.",
        CheckoutBlock.ProductUnavailable => "A product in the cart is not for sale on this storefront.",
        CheckoutBlock.NotPricedInCurrency => "A product in the cart has no price in the cart's currency.",
        CheckoutBlock.ShippingQuoteCartChanged => "The cart changed since shipping was quoted.",
        CheckoutBlock.StorefrontAccessRequired => "This storefront is password-protected.",
        _ => "The checkout was refused.",
    };

    public static int StatusFor(CartRefusal refusal) => refusal switch
    {
        CartRefusal.CurrencyConflict => StatusCodes.Status409Conflict,
        _ => StatusCodes.Status404NotFound,
    };

    public static string TitleFor(CartRefusal refusal) => refusal switch
    {
        CartRefusal.UnknownProduct => "Product not found.",
        CartRefusal.UnknownVariant => "Variant not found.",
        CartRefusal.NotPricedInCurrency => "The product is not sold in this currency.",
        CartRefusal.CurrencyConflict => "The cart is in another currency.",
        CartRefusal.LineNotFound => "The item is not in the cart.",
        CartRefusal.ProductInactive => "The product is not for sale.",
        CartRefusal.ProductNotPublished => "The product is not sold on this storefront.",
        CartRefusal.ProductDeleted => "The product no longer exists.",
        CartRefusal.StorefrontUnavailable => "This storefront is not available.",
        _ => "The cart change was refused.",
    };

    /// <summary>
    /// A refused order mutation (admin cancel, mark-delivered) — always 409, with the numeric
    /// <c>orderRefusal</c> extension (<see cref="OrderRefusal"/>). <paramref name="currentVersion"/>, when known,
    /// is the order's current <c>Version</c> so a client can retry against it after showing the fresh state.
    /// </summary>
    public static ProblemHttpResult OrderRefused(OrderRefusal refusal, string detail, uint? currentVersion = null)
    {
        var extensions = new Dictionary<string, object?> { ["orderRefusal"] = (int)refusal };
        if (currentVersion is { } version)
        {
            extensions["currentVersion"] = version;
        }

        return TypedResults.Problem(
            detail: detail, statusCode: StatusCodes.Status409Conflict, title: TitleFor(refusal), extensions: extensions);
    }

    public static string TitleFor(OrderRefusal refusal) => refusal switch
    {
        OrderRefusal.AlreadyCancelled => "The order is already cancelled.",
        OrderRefusal.PaidOrderNotCancellable => "A paid order cannot be cancelled.",
        OrderRefusal.NotConfirmed => "The order is not confirmed.",
        OrderRefusal.ChangedConcurrently => "The order was changed concurrently.",
        _ => "The order change was refused.",
    };

    /// <summary>The <c>detail</c> of <see cref="OrderRefusal.ChangedConcurrently"/> — what the UI shows the operator.</summary>
    public const string OrderChangedConcurrentlyDetail = "This order was just updated — refresh and try again.";
}
