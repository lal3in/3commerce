namespace ThreeCommerce.Ordering.Domain;

/// <summary>
/// Why a cart cannot be checked out (ADR-0059). Members 1–2 are the storefront-level gates: reported by
/// <c>GET /cart/summary</c> so the storefront can say so BEFORE the shopper pays, and enforced by checkout
/// with <see cref="CheckoutGate"/>'s message. Members 3+ are the remaining checkout refusals: every
/// <c>POST /checkout</c> refusal is RFC 9457 problem+json carrying its member as the numeric
/// <c>checkoutBlock</c> extension, so a client branches on the code, never on the text. The preview only
/// ever reports 0–2. Crosses HTTP as a NUMBER (platform invariant) — append new members, never renumber.
/// </summary>
public enum CheckoutBlock
{
    None = 0,

    /// <summary>The cart's currency is not the storefront's (ADR-0038: storefront ↔ currency is 1:1).</summary>
    CurrencyMismatch = 1,

    /// <summary>A line's only covering offers on this storefront + currency are from unapproved suppliers.</summary>
    SupplyUnavailable = 2,

    /// <summary>The cart has no lines.</summary>
    CartEmpty = 3,

    /// <summary>No real storefront was resolved (the gateway's synthetic default store) — every order needs one.</summary>
    StorefrontRequired = 4,

    /// <summary>The cart holds lines in more than one currency (legacy data; adds are single-currency).</summary>
    MixedCurrencyCart = 5,

    /// <summary>The ship-to country is outside the storefront's ship-to allowlist.</summary>
    ShipToNotServed = 6,

    /// <summary>Collect at warehouse was requested for a cart with no warehouse-fulfilled line.</summary>
    CollectNotEligible = 7,

    /// <summary>The selected shipping rate is malformed (negative amount, or no service/expiry).</summary>
    InvalidShippingSelection = 8,

    /// <summary>The selected shipping quote has expired — the client should re-quote.</summary>
    ShippingQuoteExpired = 9,

    /// <summary>The entered coupon does not apply (or lost the last redemption); see <c>couponStatus</c>.</summary>
    CouponRefused = 10,

    /// <summary>The storefront is Draft/Paused/Archived — not open for orders.</summary>
    StorefrontNotOpen = 11,

    /// <summary>A subscription line needs a signed-in member (never a guest).</summary>
    SubscriptionRequiresMember = 12,

    /// <summary>A subscription line needs a verified email address.</summary>
    SubscriptionRequiresVerifiedEmail = 13,

    /// <summary>A subscription line needs a saved payment method or direct-debit mandate.</summary>
    SubscriptionRequiresSavedPaymentMethod = 14,

    /// <summary>A catalog price drifted since the cart was priced (409) — the cart was re-priced; review it.</summary>
    PricesChanged = 15,

    /// <summary>
    /// The payment service did not answer in time (503). The checkout IS recorded and may already be paid (ADR-0074): retry
    /// with the SAME <c>Idempotency-Key</c> to re-attach to it — never a second charge.
    /// </summary>
    PaymentUnavailable = 16,

    /// <summary>
    /// The business-purchase block is invalid (ADR-0063 P3): no company name, a tax ID without its scheme (or the
    /// reverse), or a tax ID whose format does not fit its scheme. The problem's <c>field</c> names the input.
    /// </summary>
    InvalidBuyerIdentity = 17,

    /// <summary>The selected shipping quote is in another currency than the cart (ADR-0071) — refused, never converted.</summary>
    ShippingQuoteCurrencyMismatch = 18,

    /// <summary>Fulfillment did not answer in time to resolve the selected shipping quote (503) — nothing was booked; retry.</summary>
    ShippingUnavailable = 19,

    /// <summary>The cart ships, no shipping rate was selected, and its currency has no flat fallback (ADR-0071).</summary>
    ShippingRateRequired = 20,

    /// <summary>
    /// The storefront named for this checkout is not one of this tenant's projected storefronts (ADR-0072): an unknown
    /// id, another tenant's store, or a store with no currency. One answer for all three, so an id never reveals
    /// whether it exists elsewhere — and never the old silent 0 % tax.
    /// </summary>
    UnknownStorefront = 21,

    /// <summary>The <c>Idempotency-Key</c> header is unusable: too long, or not printable ASCII (ADR-0074).</summary>
    InvalidIdempotencyKey = 22,

    /// <summary>
    /// This cart was just checked out by another request (a double submit with a different or no key) — 409. Nothing was
    /// charged by THIS request; the other one owns the order (ADR-0074).
    /// </summary>
    CheckoutInProgress = 23,

    /// <summary>
    /// The checkout this <c>Idempotency-Key</c> started is closed — cancelled, or too old to re-authorize — 409. The key
    /// is spent: review the cart and check out again with a new key (ADR-0074).
    /// </summary>
    CheckoutClosed = 24,

    /// <summary>
    /// Payments refused to authorize the payment (e.g. a saved card was declined) — 402. The attempt is cancelled and the
    /// cart restored; check out again with a new key, perhaps with another card (ADR-0074).
    /// </summary>
    PaymentNotAuthorized = 25,

    /// <summary>
    /// Warehouse stock cannot cover the cart (ADR-0078) — 409, BEFORE anything is charged or recorded. The problem's
    /// <c>shortages</c> extension lists each short line (<c>productId</c>, <c>variantId</c>, <c>title</c>, <c>requested</c>,
    /// <c>available</c>); the cart is unchanged — reduce the quantity or remove the item and check out again.
    /// </summary>
    OutOfStock = 26,

    /// <summary>Fulfillment did not answer the stock reservation in time (ADR-0078) — 503; nothing was charged, retry.</summary>
    StockUnavailable = 27,

    /// <summary>
    /// A cart line's product is not sold on this storefront (ADR-0079): Inactive (or its status unknown), deleted, not
    /// published here, or its variant is gone — 400. The problem's <c>unavailableLines</c> extension lists each line
    /// (<c>productId</c>, <c>variantId</c>, <c>title</c>, <c>reason</c> = <see cref="ProductUnavailableReason"/>).
    /// </summary>
    ProductUnavailable = 28,

    /// <summary>
    /// A cart line has no price in the cart's currency (ADR-0079, audit F9) — 400, never the old fallback to a price in
    /// another currency. The problem's <c>unpricedLines</c> extension lists each line (<c>productId</c>, <c>variantId</c>,
    /// <c>title</c>).
    /// </summary>
    NotPricedInCurrency = 29,

    /// <summary>
    /// The selected shipping rate was quoted for different cart contents (ADR-0080) — 400. The parcel a quote prices is
    /// built from the cart's lines, so a quote taken before a line or a unit was added (or removed) no longer prices this
    /// cart: get shipping rates again. A quote recorded without any cart contents is refused the same way.
    /// </summary>
    ShippingQuoteCartChanged = 30,

    /// <summary>
    /// The storefront is password-protected and the request carries no valid access token for it (ADR-0083) — 403. The
    /// shopper enters the store's password on the storefront first. (A Private, InviteOnly or Preview store without a
    /// token answers <see cref="UnknownStorefront"/> instead, exactly like a store that does not exist.)
    /// </summary>
    StorefrontAccessRequired = 31,
}

/// <summary>
/// Why a cart mutation (<c>POST /cart/items</c>, <c>PUT /cart/items/…</c>) was refused. Every cart refusal
/// is RFC 9457 problem+json carrying its member as the numeric <c>cartRefusal</c> extension — the same
/// shape as checkout's <see cref="CheckoutBlock"/>. Crosses HTTP as a NUMBER — append, never renumber.
/// </summary>
public enum CartRefusal
{
    None = 0,

    /// <summary>No product with that id is in the catalog copy (404).</summary>
    UnknownProduct = 1,

    /// <summary>The product has no variant with that id (404).</summary>
    UnknownVariant = 2,

    /// <summary>The product has no price in the requested currency, so it is not sold there (404).</summary>
    NotPricedInCurrency = 3,

    /// <summary>The cart already holds another currency (409) — carts are single-currency.</summary>
    CurrencyConflict = 4,

    /// <summary>The line being updated is not in the cart (404).</summary>
    LineNotFound = 5,

    /// <summary>The product is Inactive in Catalog, or its status has not reached Ordering (404, ADR-0079).</summary>
    ProductInactive = 6,

    /// <summary>The product is not published on the storefront the cart is filled on (404, ADR-0079).</summary>
    ProductNotPublished = 7,

    /// <summary>The product was deleted from Catalog (404, ADR-0079).</summary>
    ProductDeleted = 8,

    /// <summary>
    /// The storefront the cart is filled on may not be shopped by this request (ADR-0083): Private / InviteOnly, Preview
    /// without the operator's preview token, or Password without the shopper's access token (404 — like an unknown store).
    /// </summary>
    StorefrontUnavailable = 9,
}

/// <summary>
/// The storefront-level checkout gates, kept pure so checkout and the cart preview share one wording and
/// one rule (ADR-0059, ADR-0072).
/// </summary>
public static class CheckoutGate
{
    /// <summary>
    /// WHICH storefront a checkout (or its cart preview) is for (ADR-0072, ADR-0023: browsers never supply storefront
    /// context). The gateway's <c>X-3C-Storefront-Id</c> wins whenever it names a real store; the client's id is only a
    /// HINT, used when the gateway resolved none — its synthetic default (<paramref name="syntheticDefaultId"/>, stamped
    /// for any host without a mapped store, e.g. every path-based demo store) counts as none. A hint that disagrees
    /// with a real header is ignored, never trusted. Null = no store context at all (<see cref="CheckoutBlock.StorefrontRequired"/>).
    /// Whatever id this picks must still pass <see cref="StorefrontRefusal"/>.
    /// </summary>
    public static Guid? ChooseStorefrontId(Guid? gatewayStorefrontId, Guid? clientStorefrontId, Guid syntheticDefaultId)
    {
        var gateway = gatewayStorefrontId == syntheticDefaultId ? null : gatewayStorefrontId;
        var client = clientStorefrontId == syntheticDefaultId ? null : clientStorefrontId;
        return gateway ?? client;
    }

    /// <summary>
    /// Why the chosen storefront cannot take this tenant's order, or <see cref="CheckoutBlock.None"/> (ADR-0072). THE
    /// one storefront-admission rule checkout and the cart preview share: the store must have a projected copy
    /// (<paramref name="storefront"/>), belong to <paramref name="tenantId"/> (the gateway's tenant — the copy lookup
    /// is by id, so a foreign store's copy is found and must be refused here), sell in a currency, be visible to this
    /// request (<see cref="AccessRefusal"/>, ADR-0083) and be live. There is no "no copy" fallback any more: an unknown
    /// store used to skip the currency, ship-to and live gates and charge 0 % tax.
    /// <paramref name="previewProof"/> / <paramref name="passwordProof"/>: the request carries a valid preview / password
    /// access token for this store (the API verifies the tokens; a password token counts only for the store's current
    /// <see cref="StorefrontTaxCopy.AccessVersion"/>).
    /// </summary>
    public static CheckoutBlock StorefrontRefusal(StorefrontTaxCopy? storefront, Guid tenantId, bool previewProof, bool passwordProof)
    {
        if (storefront is null || storefront.TenantId != tenantId || string.IsNullOrWhiteSpace(storefront.Currency))
        {
            return CheckoutBlock.UnknownStorefront;
        }

        var access = AccessRefusal(storefront, previewProof, passwordProof);
        if (access != CheckoutBlock.None)
        {
            return access;
        }

        return storefront.IsLive ? CheckoutBlock.None : CheckoutBlock.StorefrontNotOpen;
    }

    /// <summary>
    /// Storefront visibility (ADR-0083, plan D5) — the same rule Catalog applies to what it shows: an operator's preview
    /// token opens any store; a Preview store is otherwise closed; a Public store is open; a Password store needs the
    /// shopper's access token (<see cref="CheckoutBlock.StorefrontAccessRequired"/>); a Private or InviteOnly store (there
    /// is no invite model) is closed. A closed store answers <see cref="CheckoutBlock.UnknownStorefront"/> — the very
    /// answer an unknown store gets, so an id never reveals that a hidden store exists.
    /// </summary>
    public static CheckoutBlock AccessRefusal(StorefrontTaxCopy storefront, bool previewProof, bool passwordProof)
    {
        if (previewProof)
        {
            return CheckoutBlock.None;
        }

        if (storefront.IsPreview)
        {
            return CheckoutBlock.UnknownStorefront;
        }

        return storefront.Visibility switch
        {
            StorefrontVisibility.Public => CheckoutBlock.None,
            StorefrontVisibility.Password => passwordProof ? CheckoutBlock.None : CheckoutBlock.StorefrontAccessRequired,
            _ => CheckoutBlock.UnknownStorefront,
        };
    }

    /// <summary>The shopper-facing sentence for a <see cref="StorefrontRefusal"/> (or a missing store context).</summary>
    public static string StorefrontRefusalMessage(CheckoutBlock block) => block switch
    {
        CheckoutBlock.StorefrontRequired => "A storefront is required to check out — no store context was resolved.",
        CheckoutBlock.StorefrontNotOpen => "This storefront is not currently open for orders.",
        CheckoutBlock.StorefrontAccessRequired => "This storefront is password-protected — enter its password to shop here.",
        _ => "This storefront is not available for checkout.",
    };

    /// <summary>
    /// The currency of the first cart line that the storefront does not sell in, or null when every line is
    /// in the storefront's currency. The storefront is always a real, admitted one (<see cref="StorefrontRefusal"/>):
    /// there is no ungated "no copy" case any more (ADR-0072).
    /// </summary>
    public static string? MismatchedCurrency(IEnumerable<string> cartCurrencies, StorefrontTaxCopy storefront) =>
        cartCurrencies.FirstOrDefault(c => !string.Equals(c, storefront.Currency, StringComparison.OrdinalIgnoreCase));

    /// <summary>The 400 checkout returns (and the preview reports) for a cart in another currency.</summary>
    public static string CurrencyMismatchMessage(string cartCurrency, string storefrontCurrency) =>
        $"Cart is in {cartCurrency.ToUpperInvariant()}; this store sells in {storefrontCurrency.ToUpperInvariant()} — empty the cart to shop here.";

    /// <summary>The 400 checkout returns (and the preview reports) for a line with no approved supply here.</summary>
    public static string SupplyUnavailableMessage(string title) =>
        $"{title} is currently unavailable on this store; its supplier is not approved. Remove it to check out.";
}
