using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text.Json;
using MassTransit;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Fulfillment;
using ThreeCommerce.BuildingBlocks.Contracts.Ordering;
using ThreeCommerce.BuildingBlocks.Contracts.Payments;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.BuildingBlocks.Contracts.Tax;
using ThreeCommerce.Ordering.Domain;
using ThreeCommerce.Ordering.Infrastructure;
using ThreeCommerce.Ordering.Infrastructure.Sagas;

namespace ThreeCommerce.Ordering.Api.Endpoints;

public static class CheckoutEndpoints
{
    /// <summary>How long checkout waits for Fulfillment to resolve the selected shipping quote (ADR-0071).</summary>
    private static readonly RequestTimeout ShippingQuoteTimeout = RequestTimeout.After(s: 10);

    /// <summary>How long checkout waits for Fulfillment to hold the cart's warehouse stock (ADR-0078).</summary>
    private static readonly RequestTimeout StockReservationTimeout = RequestTimeout.After(s: 10);

    /// <summary>
    /// How long a checkout's stock hold outlives the payment window (ADR-0078). The saga cancels an unpaid checkout at the
    /// window (ADR-0073) and that cancellation releases the hold; the hold's own expiry only bounds a checkout that was
    /// never recorded (Fulfillment answered after checkout gave up, a crash between reserving and committing).
    /// </summary>
    public static readonly TimeSpan StockHoldGrace = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The deployment's flat-fallback configuration (<c>Shipping:FlatFallback:&lt;ISO&gt;</c> and the opt-in
    /// <c>Shipping:FlatFallback:Default</c>, MAJOR units, invariant culture; ADR-0071). <c>off</c> disables a currency's
    /// fallback (null); a negative or unparseable value is ignored. See <see cref="ShippingCharge.FlatFallbackMinor"/>.
    /// </summary>
    public static IReadOnlyDictionary<string, decimal?> FlatFallbackOverrides(IConfiguration config)
    {
        var overrides = new Dictionary<string, decimal?>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in config.GetSection("Shipping:FlatFallback").GetChildren())
        {
            var key = entry.Key.Trim().ToUpperInvariant() == ShippingCharge.DefaultKey.ToUpperInvariant()
                ? ShippingCharge.DefaultKey
                : entry.Key.Trim().ToUpperInvariant();
            if (string.Equals(entry.Value?.Trim(), "off", StringComparison.OrdinalIgnoreCase))
            {
                overrides[key] = null;
            }
            else if (decimal.TryParse(entry.Value, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var major)
                && major >= 0)
            {
                overrides[key] = major;
            }
        }

        return overrides;
    }

    /// <summary>The flat fallback for <paramref name="currency"/> in minor units on this deployment, or null when it has none.</summary>
    public static long? FlatShippingMinorFor(string currency, IConfiguration config) =>
        ShippingCharge.FlatFallbackMinor(currency, FlatFallbackOverrides(config));

    public static IEndpointRouteBuilder MapCheckout(this IEndpointRouteBuilder app)
    {
        app.MapPost("/checkout", Checkout).WithTags("Checkout");
        return app;
    }

    /// <summary>
    /// Returns 201 once the payment intent exists — never blocks on the saga (api.md §3).
    /// Requests the intent synchronously via RequestClient; the saga owns the async remainder.
    /// Every refusal is problem+json with a numeric <c>checkoutBlock</c> (see <see cref="OrderingProblems"/>):
    /// 400 for a cart/request the shopper must change, 409 on catalog price drift, a cart already being checked out or a
    /// closed checkout, 402 when Payments refuses the authorization, 503 when Payments times out.
    /// <para>
    /// Idempotent (ADR-0074, audit money F23 / messaging F14): the attempt, its saga (<c>CartSubmitted</c>) and the cart
    /// clear commit in ONE transaction BEFORE Payments is asked to authorize, under a per-cart lock — so money can only
    /// ever move for a recorded checkout, and a double submit of one cart can never reach Payments twice. A request with
    /// an <c>Idempotency-Key</c> the cart already used re-attaches to that checkout (same order id, same payment key,
    /// same intent) and answers as the first one did.
    /// </para>
    /// </summary>
    private static async Task<Results<Created<CheckoutResponse>, ProblemHttpResult>> Checkout(
        CheckoutRequest request,
        HttpContext http,
        CartService carts,
        OrderingDbContext db,
        IRequestClient<AuthorizePayment> authorize,
        IRequestClient<ResolveShippingQuote> shippingQuotes,
        IRequestClient<ReserveStock> stock,
        IPublishEndpoint publisher,
        PromotionRedemptionService redemptions,
        TimeProvider time,
        IConfiguration config,
        IServiceScopeFactory scopes,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        // Buyer identity (ADR-0063 P3) is pure request shape, so it is checked before anything is loaded: the
        // bill-to address (the ship-to address when none is given) and the optional business-purchase block,
        // whose tax ID is format-checked per scheme. A refusal names the field at fault. Neither ever changes
        // the amount charged — no reverse charge until phase 2 (§ 12 D5).
        BillToAddress billTo;
        BusinessBuyer? buyer;
        try
        {
            (billTo, buyer) = ResolveBuyerIdentity(request);
        }
        catch (BuyerIdentityException ex)
        {
            return BuyerIdentityRefused(ex);
        }

        // The shopper's Idempotency-Key (ADR-0074): one key = one checkout of this cart. Optional — a client without one
        // still gets the cart lock below (a double submit never charges twice), just no re-attach on retry.
        var checkoutKey = CheckoutIdempotency.Normalize(http.Request.Headers[CheckoutIdempotency.HeaderName].FirstOrDefault(), out var keyError);
        if (keyError is not null)
        {
            return OrderingProblems.CheckoutRefused(CheckoutBlock.InvalidIdempotencyKey, keyError);
        }

        var logger = loggers.CreateLogger("ThreeCommerce.Ordering.Checkout");
        var userId = CartEndpoints.UserId(http.User);
        var cartKey = CartEndpoints.EnsureCartKey(http);

        // ONE checkout of a cart at a time (ADR-0074): everything from reading the cart to committing the attempt runs
        // under a per-cart lock, so a concurrent second submit reads the cart only after the first has cleared it — and
        // then either finds the first one's key (re-attach) or an empty cart. Released before Payments is called.
        await using var cartLock = await CheckoutCartLock.AcquireAsync(db, CheckoutCartLock.OwnerOf(userId, cartKey), ct);
        var cart = await carts.GetOrCreateAsync(userId, cartKey, ct);

        // A key this cart already used: the shopper is retrying (a timeout, a lost response, a double click). Answer from
        // THAT checkout — never price, reserve or authorize a second one.
        if (checkoutKey is not null && await FindKeyedAttemptAsync(db, cart.Id, checkoutKey, ct) is { } keyed)
        {
            await cartLock.ReleaseAsync();
            return await ReattachAsync(keyed, http, db, authorize, scopes, time, logger, ct);
        }

        if (cart.Items.Count == 0)
        {
            return OrderingProblems.CheckoutRefused(CheckoutBlock.CartEmpty, "Cart is empty.");
        }

        // Resolve tenant + storefront + the offer read model UP FRONT: an active, in-window offer for this
        // storefront (offer-as-price, ADR-0028) sets the CHARGED price, so it must be known before prices are
        // revalidated below. The storefront also gates shipping and rides AuthorizePayment for attribution.
        //
        // WHICH storefront, and whether it may sell at all, is ONE shared rule (StorefrontContext, ADR-0072): the
        // gateway's real X-3C-Storefront-Id wins; the body's storefrontId is only a hint for when the gateway resolved
        // none (its synthetic default — every path-based demo store), never trusted over it. Either way the store must
        // be a projected copy of THIS tenant, sell in a currency and be live — an unknown, foreign or closed store is a
        // 400, never the old ungated 0 %-tax "no copy" path. No store context at all is still StorefrontRequired
        // (every order belongs to a real storefront, rev_5). This runs before anything is priced or authorized.
        var storefront = await StorefrontContext.ResolveAsync(http, request.StorefrontId, db, config, ct);
        if (!storefront.Admitted)
        {
            return OrderingProblems.CheckoutRefused(storefront.Refusal, storefront.Message!);
        }

        var checkoutTenantId = storefront.TenantId;
        var tenantId = checkoutTenantId;
        // THIS storefront's projected config (ADR-0008): its currency gates the cart here, and the same copy later
        // drives the ship-to allowlist, the storefront-wide discount and tax.
        var storefrontCopy = storefront.Storefront!;
        var storefrontId = storefrontCopy.StorefrontId;

        var currency = cart.Items[0].Currency;
        // Carts are single-currency (guarded at add + merge); reject legacy/mixed data instead of
        // summing unlike units into a wrong charge.
        if (cart.Items.Any(i => !string.Equals(i.Currency, currency, StringComparison.OrdinalIgnoreCase)))
        {
            return OrderingProblems.CheckoutRefused(
                CheckoutBlock.MixedCurrencyCart, "Cart contains items in different currencies; empty it and re-add items.");
        }

        // An order's currency IS its storefront's currency (ADR-0038 storefront ↔ currency 1:1; ADR-0045
        // books the sale to that store's own ledger accounts). The cart cookie is shared by every store on a
        // host, so a cart filled on the EUR store can reach the AUD store's checkout — that used to book a
        // EUR order to an AUD store. Refuse it before anything is priced or authorized (ADR-0059).
        if (CheckoutGate.MismatchedCurrency(cart.Items.Select(i => i.Currency), storefrontCopy) is { } wrongCurrency)
        {
            return OrderingProblems.CheckoutRefused(CheckoutBlock.CurrencyMismatch, CheckoutGate.CurrencyMismatchMessage(wrongCurrency, storefrontCopy.Currency));
        }

        // Product sellability (ADR-0079, audit money F8 / security F-B / messaging F2): only a product that is Active in
        // Catalog, not deleted, and PUBLISHED on this storefront is sold here — the rule the public catalog shows by. A
        // line added before the product was deactivated, deleted or unpublished is refused with every such line listed,
        // before anything is priced, reserved or charged.
        var sellability = await CartSellability.LoadAsync(db, cart.Items, storefrontId, ct);
        var unavailableProducts = CartSellability.Unavailable(cart.Items, storefrontId, sellability);
        if (unavailableProducts.Count > 0)
        {
            return CartSellability.Refused(unavailableProducts);
        }

        // offerCopies is reused for the shipping gate, the offer price override, and the per-line attempt build.
        var cartProductIds = cart.Items.Select(i => i.ProductId).Distinct().ToList();
        var offerCopies = await db.OfferCopies.AsNoTracking()
            .Where(o => o.TenantId == checkoutTenantId && cartProductIds.Contains(o.ProductId))
            .ToListAsync(ct);
        // Threshold promotions (ADR-0051): the tenant's active promotions for this storefront (or all
        // storefronts), read from the local projection — checkout never queries Catalog (ADR-0008).
        // Currency, window and threshold are all decided by the shared PromotionEvaluator below.
        var promotionCopies = await db.PromotionCopies.AsNoTracking()
            .Where(p => p.TenantId == checkoutTenantId && p.Active
                && (p.StorefrontId == null || p.StorefrontId == storefrontId))
            .ToListAsync(ct);
        var now = time.GetUtcNow();

        // Approval-gated availability (DECISION A, strict): an unapproved supplier's offer never counts —
        // not for pricing, not for fulfilment, not at checkout. Load which of the offers' suppliers are
        // approved (SupplierApprovalCopy, fed by Entity's SupplierApprovalChanged), then gate every
        // resolution below on that set. A line whose ONLY covering offers are unapproved has no valid
        // supply and is rejected. Offerless products are unaffected (no supplier to gate — scope guard).
        var offerSupplierIds = offerCopies.Select(o => o.SupplierId).Distinct().ToList();
        var approvedSupplierIds = (await db.SupplierApprovalCopies.AsNoTracking()
            .Where(s => s.Approved && offerSupplierIds.Contains(s.SupplierId))
            .Select(s => s.SupplierId)
            .ToListAsync(ct)).ToHashSet();

        // The availability gate is CATALOG'S gate, per storefront AND currency (ADR-0059, matching the
        // ADR-0048 listing/detail rule): a line is refused only when the offers covering it on THIS store in
        // THIS currency are all from unapproved suppliers. An offer approved for another store or currency
        // used to unlock it here (sold although the listing hid it), and an unapproved one there used to
        // block it here (listed but refused) — shown == sellable == charged.
        var unavailableLine = cart.Items.FirstOrDefault(i => !OfferResolution.IsSupplyAvailable(
            offerCopies, checkoutTenantId, i.ProductId, i.VariantId, storefrontId, i.Currency, approvedSupplierIds));
        if (unavailableLine is not null)
        {
            return OrderingProblems.CheckoutRefused(CheckoutBlock.SupplyUnavailable, CheckoutGate.SupplyUnavailableMessage(unavailableLine.Title));
        }

        // THE offer of each line (owner, 2026-10-15): one offer decides its price, supply (fulfilment, supplier,
        // billing mode) and supplier cost — the offer whose price is charged below when one sets it, else the
        // best of the SAME set the gate above just checked (approved offers covering this storefront or all, in
        // this currency; ADR-0059). Resolved once and reused for the shipping gate, collect-at-warehouse, the
        // recurring gate and the attempt lines; its unit cost is snapshotted on the line so the COGS accrual
        // (OrderStatusConsumer) and its RMA reversal use this offer and nothing else. Null only for a line with
        // no covering offer (offerless → catalogue price, Unassigned).
        var lineOffers = cart.Items
            .Select(i => OfferResolution.ResolveLineOffer(
                offerCopies, checkoutTenantId, i.ProductId, i.VariantId, storefrontId, i.Currency, now, approvedSupplierIds))
            .ToList();

        // Re-validate prices against the current catalog copy (plan edge case: price drift → 409), then apply
        // the offer-as-price override: when an effective offer applies to a line's storefront, its price is the
        // AUTHORITATIVE charge (shown == charged), so it wins over the catalog price and does NOT trip the drift
        // 409 — the shopper saw that offer price on the storefront.
        var priceChanged = false;
        var unpriced = new List<CartItem>();
        foreach (var item in cart.Items)
        {
            var original = item.UnitPriceMinor;
            // Revalidate against the tenant's current price in the cart item's currency (per-currency pricing). No price
            // in that currency is null — never the product's base price in another currency (audit F9).
            var catalogPrice = CartSellability.CatalogPrice(item, sellability);
            var offerPrice = OfferResolution.ResolvePricingOffer(
                offerCopies, checkoutTenantId, item.ProductId, item.VariantId, storefrontId, item.Currency, now, approvedSupplierIds)?.PriceMinor;

            // The offer price (when one is effective) is the authoritative charge; else fall back to the
            // current catalog price. Only a CATALOG drift (no offer overriding it) trips the review-your-cart
            // 409 — the offer price is what the shopper saw on the storefront, so charge it without a 409.
            if ((offerPrice ?? catalogPrice) is { } price)
            {
                item.UnitPriceMinor = price;
            }

            if (offerPrice is null && catalogPrice is { } cp && cp != original)
            {
                priceChanged = true;
            }

            if (offerPrice is null && catalogPrice is null)
            {
                unpriced.Add(item);
            }
        }

        // A line with neither an effective offer price nor a catalogue price in the cart's currency is not sold in that
        // currency (ADR-0038: "a product missing a price in the requested currency is hidden") — refuse it, listing the
        // lines, instead of charging a figure denominated in another currency (audit F9). Nothing was saved.
        if (unpriced.Count > 0)
        {
            return CartSellability.NotPriced(unpriced, currency);
        }

        // Ship-to allowlist (cross-border guardrail): reject a destination the storefront doesn't serve
        // BEFORE authorizing any payment. Empty allowlist / no projected config = ships worldwide.
        // storefrontId + storefrontCopy are resolved up front (above) — reuse them here.
        var shipToCountry = request.ShippingAddress.Country.Trim().ToUpperInvariant();
        if (storefrontCopy.ShipToCountries.Count > 0 && !storefrontCopy.ShipToCountries.Contains(shipToCountry))
        {
            return OrderingProblems.CheckoutRefused(
                CheckoutBlock.ShipToNotServed, $"This storefront does not ship to {shipToCountry}.",
                new Dictionary<string, object?> { ["shipToCountry"] = shipToCountry });
        }

        // Per-product, per-country ship rules (projected from Catalog via ProductUpserted, ADR-0008).
        // The copies were loaded up front as entities (CartSellability.LoadAsync — not a .Select of the property) so EF
        // applies the jsonb ShipRules value converter on materialization; a projected converted collection comes back empty.
        ProductShipRule? RuleFor(Guid productId) =>
            sellability.Products.GetValueOrDefault(productId)?.RuleFor(shipToCountry);

        var subtotal = cart.Items.Sum(i => i.UnitPriceMinor * i.Quantity);
        // Shipping is waived only when EVERY line's resolved rule marks shipping already covered.
        var allShippingCovered = cart.Items.All(i => RuleFor(i.ProductId)?.ShippingCovered == true);

        // Storefront-wide discount (rev_disc): a per-storefront percentage deducted from the ITEMS' subtotal
        // only — never shipping, never tax — applied AFTER the per-line offer/catalog price resolved above
        // (it rides on whatever the shopper was charged per line). Basis points come from the same projected
        // StorefrontTaxCopy (by storefront id) fetched for the ship-to gate. Capped at the subtotal so the
        // discount can never exceed the goods value (nor turn the order negative), matching PricingEngine.
        var discountBps = storefrontCopy.DiscountBasisPoints;
        // It is combined with the promotion discount (ADR-0051) only AFTER shipping is final — see below.
        var storefrontDiscountMinor = StorefrontDiscount.MinorFor(subtotal, discountBps);

        // Gate shipping from the OfferCopy read model (loaded up front): only a cart with at least one
        // shippable line is charged shipping — a non-shippable (e.g. digital/service/usage) order ships
        // nothing and must not pay shipping (mt4 / ADR-0028). Which product types ship is the tenant's
        // configurable ProductType policy (projected as ProductTypeShippingPolicyCopy); when no policy copy
        // or a line's product type is unknown, it falls back to the fulfilment-type gate.
        var shippingPolicy = await db.ProductTypeShippingPolicyCopies.AsNoTracking()
            .FirstOrDefaultAsync(p => p.TenantId == checkoutTenantId, ct);
        var anyShippable = lineOffers.Any(offer => LineRequiresShipping(offer, shippingPolicy));

        // "Collect at warehouse" (mt4 / ADR-0028): the shopper elects to collect the order from the fulfilling
        // supplier's warehouse instead of carrier delivery. Eligible only when the cart has at least one
        // physical Warehouse-fulfilment line from an approved supplier — that line's stock is collected, not
        // shipped. A collect order carries NO carrier and ZERO shipping and records the warehouse address it
        // is collected from (projected from Entity into SupplierWarehouseCopy). An ineligible collect request
        // is rejected so the client falls back to a shipped rate — normal shipped/dropship flows are untouched.
        SupplierWarehouseCopy? collectWarehouse = null;
        if (request.CollectAtWarehouse)
        {
            var warehouseOffer = lineOffers.FirstOrDefault(o => o is { FulfilmentType: FulfilmentType.Warehouse });
            if (warehouseOffer is null)
            {
                return OrderingProblems.CheckoutRefused(
                    CheckoutBlock.CollectNotEligible, "Collect at warehouse is only available for warehouse-fulfilled items.");
            }

            collectWarehouse = await db.SupplierWarehouseCopies.AsNoTracking()
                .FirstOrDefaultAsync(w => w.SupplierId == warehouseOffer.SupplierId, ct);
        }

        // Shipping is NEVER a client amount (ADR-0071, audit F6/F20). The shopper's selected rate is a quote id that
        // Fulfillment recorded when it quoted; checkout asks Fulfillment for that record and charges ITS amount, after
        // checking the quote was for this storefront, this ship-to country + postcode, is unexpired and is in the cart's
        // currency (a rate in another currency is refused — nothing here converts currencies). With no selected rate, the
        // charge is the cart currency's flat fallback (exponent-aware). A client that still posts an amount without a
        // quote is refused rather than silently charged a different figure than it showed; with a quote, it is ignored.
        // Collect-at-warehouse ignores any selection (no carrier, zero shipping).
        var shipsByCarrier = anyShippable && !request.CollectAtWarehouse;
        var shippingMinor = 0L;
        if (!request.CollectAtWarehouse)
        {
            if (request.SelectedShippingQuoteId is { } quoteId)
            {
                ShippingQuoteResolution quote;
                try
                {
                    quote = (await shippingQuotes.GetResponse<ShippingQuoteResolution>(
                        new ResolveShippingQuote(quoteId, checkoutTenantId), ct, ShippingQuoteTimeout)).Message;
                }
                catch (RequestTimeoutException)
                {
                    // 503, not 400: nothing was reserved or booked yet, so the client may simply retry.
                    return OrderingProblems.CheckoutRefused(CheckoutBlock.ShippingUnavailable, "Shipping service unavailable; please retry.");
                }

                var (quoteBlock, quoteDetail) = ShippingCharge.JudgeQuote(
                    quote, storefrontId, currency, shipToCountry, request.ShippingAddress.Postcode,
                    ShippingCartSignature.Of(cart.Items), now);
                if (quoteBlock != CheckoutBlock.None)
                {
                    return OrderingProblems.CheckoutRefused(quoteBlock, quoteDetail!);
                }

                shippingMinor = shipsByCarrier ? quote.AmountMinor : 0L;
            }
            else if (request.SelectedShippingAmountMinor is not null)
            {
                return OrderingProblems.CheckoutRefused(
                    CheckoutBlock.InvalidShippingSelection,
                    "A shipping amount is not accepted; select a quoted shipping rate (selectedShippingQuoteId).");
            }
            else if (shipsByCarrier && !allShippingCovered)
            {
                if (FlatShippingMinorFor(currency, config) is not { } flat)
                {
                    return OrderingProblems.CheckoutRefused(
                        CheckoutBlock.ShippingRateRequired, $"Select a shipping rate: there is no standard shipping charge in {currency.ToUpperInvariant()}.");
                }

                shippingMinor = flat;
            }
        }

        // Waive shipping AFTER the selected-shipping guards so a covered order still validates its quote.
        if (allShippingCovered)
        {
            shippingMinor = 0;
        }

        // Threshold promotions (ADR-0051) are evaluated HERE, last on the shipping side, through the SAME
        // PromotionEvaluator that PricingEngine and GET /cart/summary use — the promotion algorithm exists
        // in exactly one place. shippingMinor is only final after the non-shippable / collect-at-warehouse /
        // quote-validation / allShippingCovered guards above, so a free-shipping promotion scores its
        // benefit against the rate the cart would ACTUALLY pay (0 when the cart already ships free) and can
        // never resurrect a rate a quote guard rejected — it only ever zeroes an already-computed charge.
        // The measurement base is each line's UnitPriceMinor, i.e. the offer-resolved effective selling
        // price settled above (ADR-0047/0048), excluding tax, shipping and fees.
        var promotionLines = cart.Items
            .Select(i => new PromotionLine(i.ProductId, i.UnitPriceMinor, i.Quantity))
            .ToList();

        // Coupon code (ADR-0052). A coupon is a CODE-GATED promotion, so the only new work here is
        // deciding whether the shopper's code unlocks one — the discount itself still comes from the same
        // shared evaluator. The lookup is by (tenant, code) WITHOUT the storefront/active/window filters,
        // so a real code aimed at another store reports "wrong storefront" instead of "unknown code".
        // An entered code that does not apply is a hard 400: the shopper was shown a discounted total, and
        // silently charging the undiscounted one would break "shown == charged" in the worst direction.
        var enteredCode = CouponValidator.Normalize(request.CouponCode);
        var customerKey = PromotionRedemption.CustomerKeyFor(userId, request.Email);
        var (couponPromotion, couponEvaluation) = await redemptions.ResolveCouponAsync(
            enteredCode, checkoutTenantId, storefrontId, currency, promotionLines, customerKey, now, ct);
        if (enteredCode is not null && !couponEvaluation.IsApplied)
        {
            return CouponRefused(couponEvaluation.Status, enteredCode);
        }

        var promotionOutcome = PromotionEvaluator.Evaluate(
            promotionLines, promotionCopies, checkoutTenantId, storefrontId, currency, shippingMinor, now, enteredCode);
        if (promotionOutcome.FreeShippingApplied)
        {
            shippingMinor = 0;
        }

        // The promotion discount and the storefront-wide discount (a store SETTING, never governed by the
        // combinable flag) stack additively and are jointly capped at the subtotal, so the goods can never
        // be discounted below zero. Same shape as PricingEngine.
        var discountMinor = Math.Clamp(promotionOutcome.DiscountMinor + storefrontDiscountMinor, 0, subtotal);

        // Storefront tax (ADR-0008 projection, ADR-0038 semantics): rate + inclusiveness come from THIS
        // storefront's projected config — storefrontCopy, already loaded above for the ship-to gate — and
        // never from a by-currency scan, which happily returned an unrelated tenant's storefront (rev_tax:
        // a 0% EUR store charged the 25% store's rate, and its inclusiveness with it).
        // Inclusive regimes (AU GST / EU VAT): the tenant's shelf prices already CONTAIN the tax — the
        // shopper pays exactly the listed amount and the contained portion is reported informationally.
        // Exclusive regimes (US sales tax): tax is added on goods + shipping.
        // A closed (not live), unknown or foreign storefront never reaches this point: StorefrontContext refused it up
        // front (ADR-0072), so there is no silent 0 % "no copy" tax any more.

        // Checkout does not compute tax: it describes each line to THE tax seam (ADR-0063 § 7.1, P1) — its value,
        // its share of the discount, and whether its ship rule exempts it — and charges what the strategy answers.
        // The discount reduces the taxable base EXACTLY, per line (ADR-0051): the promotion part is the evaluator's
        // per-line vector and the storefront-wide part a uniform percentage spread by line value (largest
        // remainder, so the parts sum to the whole). A line whose ship rule says ChargeDestinationTax=false is
        // exempt; the shopper still pays for it — only the tax shrinks (ProductShipRule).
        var lineTotalsMinor = cart.Items.Select(i => (long)i.UnitPriceMinor * i.Quantity).ToArray();
        var storefrontLineDiscounts = PromotionEvaluator.AllocateProportionally(storefrontDiscountMinor, lineTotalsMinor);
        var taxLines = cart.Items
            .Select((item, index) => new TaxLineInput(
                lineTotalsMinor[index],
                promotionOutcome.LineDiscountsMinor[index] + storefrontLineDiscounts[index],
                RuleFor(item.ProductId) is { ChargeDestinationTax: false } ? TaxExemptionReason.DestinationShipRule : TaxExemptionReason.None,
                Fulfilment: lineOffers[index]?.FulfilmentType ?? FulfilmentType.Unassigned))
            .ToList();
        // THE strategy is chosen by this storefront's tax jurisdiction (ADR-0063 P1b): an EU Member State selects the
        // OSS-aware strategy (destination VAT over the EUR 10,000 threshold), anything else — every non-EU and every
        // unconfigured store — keeps its single configured rate, unchanged. Each line is supplied where its kind says
        // (ADR-0063 § 16, PlaceOfSupply): goods at the ship-to country, an electronically supplied service (its offer's
        // fulfilment type) at the bill-to country. The seller's running total is read only when it can matter: an EU
        // store with some part of the sale going into another Member State. The addresses' regions and postcodes decide
        // the territory (EuVatTerritories): a special territory outside the EU VAT area is an export, zero-rated, and
        // Northern Ireland is XI for goods.
        var taxInput = new TaxCalculationInput(
            currency, shipToCountry, taxLines, shippingMinor, shipToCountry, billTo.Country,
            ShipRegion: request.ShippingAddress.Region, ShipPostcode: request.ShippingAddress.Postcode,
            BillRegion: billTo.Region, BillPostcode: billTo.Postcode);
        var distanceSales = TaxStrategySelector.NeedsDistanceSalesTurnover(storefrontCopy, taxInput)
            ? await db.EuDistanceSalesTurnoverAsync(tenantId, now, ct)
            : EuDistanceSalesTurnover.None;
        var tax = TaxStrategySelector.For(storefrontCopy, distanceSales, now).TaxFor(taxInput);
        var taxMinor = tax.TaxMinor;
        // What the strategy taxed each line for. A strategy that does not tax by destination (every non-EU store)
        // reports none: the sale and its every line are then recorded at the ship-to country, as before.
        var taxDestination = tax.SaleDestination ?? shipToCountry;
        string LineTaxDestination(int index) => tax.LineDestinations?[index] ?? shipToCountry;
        // ADR-0063 § 16, per-destination OSS tax accounts: the OSS part of the tax by Member State of consumption, so Payments
        // posts each destination's VAT to its own liability account (an OSS return is filed per destination).
        var ossTax = OssTaxShares.Of(tax, storefrontCopy.TaxJurisdiction, shipToCountry);

        // Inclusive (AU GST / EU VAT, ADR-0038): the listed price IS the charge and the tax is contained in it.
        // Exclusive (US sales tax): the tax is added on top.
        var chargeBaseMinor = subtotal - discountMinor + shippingMinor;
        var netMinor = tax.TaxInclusive ? chargeBaseMinor : chargeBaseMinor + taxMinor;

        if (priceChanged)
        {
            await db.SaveChangesAsync(ct);
            // 409 problem+json whose extensions carry the RE-PRICED totals under CheckoutResponse's own field
            // names (and its legacy "message"), so a client that read the old 409 body still finds them.
            const string pricesChanged = "Prices changed; review your cart.";
            return OrderingProblems.CheckoutRefused(CheckoutBlock.PricesChanged, pricesChanged, new Dictionary<string, object?>
            {
                ["netMinor"] = subtotal,
                ["discountMinor"] = discountMinor,
                ["shippingMinor"] = shippingMinor,
                ["taxMinor"] = taxMinor,
                ["grossMinor"] = netMinor,
                ["currency"] = currency,
                ["message"] = pricesChanged,
                ["freeShippingApplied"] = promotionOutcome.FreeShippingApplied,
                ["appliedPromotionIds"] = promotionOutcome.AppliedPromotionIds,
            });
        }

        var paymentOption = NormalizePaymentOption(request.PaymentOption);
        var paymentInstrumentSummary = PaymentInstrumentSummary(paymentOption, request.PaymentInstrumentSummary);

        var orderId = Guid.CreateVersion7();
        // The PSP idempotency key is the order id, so a re-attached retry re-sends the SAME key (ADR-0074).
        var paymentKey = orderId.ToString();

        // tenantId + storefrontId were resolved up front (they gate the offer price + shipping); the
        // storefront rides the AuthorizePayment request → Payment so the sale posts to the store's accounts.

        // A recurring (subscription/periodic) line can only be purchased by a verified, signed-in member
        // with a reusable payment instrument — never as a guest, and never with a one-off card, so renewals
        // can charge off-session (a stored card or a direct-debit mandate). Non-recurring carts are
        // unaffected. email_verified rides the gateway-minted internal claims (InternalClaimsMinter).
        var hasRecurringLine = lineOffers.Any(o => o?.BillingMode == BillingMode.Recurring);
        if (hasRecurringLine)
        {
            if (userId is null)
            {
                return OrderingProblems.CheckoutRefused(
                    CheckoutBlock.SubscriptionRequiresMember, "Sign in as a member to purchase a subscription.");
            }

            if (!string.Equals(http.User.FindFirstValue("email_verified"), "true", StringComparison.OrdinalIgnoreCase))
            {
                return OrderingProblems.CheckoutRefused(
                    CheckoutBlock.SubscriptionRequiresVerifiedEmail, "Verify your email address to purchase a subscription.");
            }

            if (request.SavedPaymentMethodId is null)
            {
                return OrderingProblems.CheckoutRefused(
                    CheckoutBlock.SubscriptionRequiresSavedPaymentMethod,
                    "A saved payment method or direct-debit mandate is required for a subscription.");
            }
        }

        // RESERVE the coupon LAST, immediately before the payment is authorized (ADR-0052). The charged
        // amount is fixed by this request, so the redemption has to be locked in now: reserving at
        // confirmation instead would let two shoppers both be charged a "last one" price and only one be
        // honoured. It is deliberately placed AFTER every remaining 400 guard above (the recurring-line
        // gates), so a rejected checkout can never strand a hold; a lost race for the cart releases it, and
        // once the attempt is recorded the saga releases it on cancellation / payment failure / checkout expiry
        // (an authorization Payments refuses cancels through the saga too, ADR-0074).
        // Only a coupon that actually WON *and was worth something* is reserved. Two ways to be worth
        // nothing: out-competed by a better promotion (never in the winning set at all), or a winner whose
        // reward is 0 here — a free-shipping code on a cart that pays no shipping, which wins its
        // comparison at benefit 0 and would otherwise spend a single-use allowance on nothing (rev_zero).
        // ValuedPromotionIds is the winning set minus exactly those.
        var couponReserved = false;
        if (couponPromotion is not null && customerKey is not null
            && promotionOutcome.ValuedPromotionIds.Contains(couponPromotion.PromotionId))
        {
            var reservation = await redemptions.TryReserveAsync(
                couponPromotion, checkoutTenantId, orderId, customerKey, now, ct);
            if (reservation != CouponStatus.Applied)
            {
                // Lost the race for the last redemption between the preview and now. Refuse rather than
                // charge a discount we cannot honour.
                return CouponRefused(reservation, enteredCode);
            }

            couponReserved = true;
        }

        // HOLD THE WAREHOUSE STOCK (ADR-0078, audit D3) — the last gate, still before anything is recorded or charged:
        // Fulfillment (the single stock owner) holds every Warehouse line in full, or nothing and says what is short, so
        // two shoppers can never both pay for the last unit. Dropship / digital / service / offerless lines hold no
        // stock. A refusal gives the coupon hold back; the stock hold is released when the order is cancelled (any
        // reason), consumed when it is confirmed, and lapses on its own a grace after the payment window.
        var stockLines = cart.Items
            .Select((item, index) => (item, offer: lineOffers[index]))
            .Where(x => x.offer?.FulfilmentType == FulfilmentType.Warehouse)
            .Select(x => new StockLine(x.item.ProductId, StockVariant(x.item.VariantId), x.item.Quantity))
            .ToList();
        var stockHeld = false;
        if (stockLines.Count > 0)
        {
            StockReservationResult held;
            try
            {
                held = (await stock.GetResponse<StockReservationResult>(
                    new ReserveStock(orderId, tenantId, stockLines, now + CheckoutStateMachine.PaymentWindow + StockHoldGrace),
                    ct, StockReservationTimeout)).Message;
            }
            catch (RequestTimeoutException)
            {
                // Nothing was recorded or charged, so the shopper may retry. Fulfillment may still hold stock for this
                // order id, which nothing will ever buy: tell it to let go (a tombstone if the hold hasn't landed yet).
                logger.LogWarning("Checkout {OrderId}: Fulfillment did not answer the stock reservation in time", orderId);
                await AbandonStockAsync(db, publisher, orderId, tenantId, "stock reservation timed out", ct);
                if (couponReserved)
                {
                    await redemptions.ReleaseAsync(orderId, now, ct);
                }

                return OrderingProblems.CheckoutRefused(CheckoutBlock.StockUnavailable, "Stock could not be checked right now; please retry.");
            }

            if (!held.Reserved)
            {
                if (couponReserved)
                {
                    await redemptions.ReleaseAsync(orderId, now, ct);
                }

                return OutOfStockRefused(held.Shortages, cart.Items);
            }

            stockHeld = true;
        }

        // The shipping INCOME the ledger books (ADR-0077): net of the shipping's own tax, which is already inside TaxMinor.
        // On an inclusive store the shipping charge contains its VAT/GST, so sending the charge booked that tax twice —
        // once as tax, once as shipping income — and short-booked product revenue by the same amount.
        var shippingIncomeMinor = tax.TaxInclusive ? Math.Max(0, shippingMinor - tax.Shipping.TaxMinor) : shippingMinor;

        // The exact authorization this checkout asks for — stored on the attempt so a retry re-sends it verbatim (the PSP
        // sees identical parameters under the same idempotency key, ADR-0074).
        var authorizeMessage = new AuthorizePayment(orderId, netMinor, currency, paymentKey, userId, request.SavedPaymentMethodId, request.SavePaymentMethod, request.ShippingAddress.Country, paymentOption, storefrontId, taxMinor, shippingIncomeMinor, TenantId: tenantId,
            OssTax: ossTax.Count == 0 ? null : ossTax.Select(s => new OssTaxDestination(s.Country, s.TaxMinor)).ToArray());

        // Each line's supply is the lineOffers entry resolved up front (ResolveLineOffer — the offer that also
        // set its price, drawn from the sell gate's set): the OfferCopy read model is fed by Catalog's
        // OfferChanged events. No offer → Unassigned.
        var attempt = new CheckoutAttempt
        {
            Id = orderId,
            TenantId = tenantId,
            StorefrontId = storefrontId,
            UserId = userId,
            Email = request.Email,
            Status = CheckoutAttemptStatus.AwaitingPayment,
            NetMinor = subtotal,
            ShippingMinor = shippingMinor,
            DiscountMinor = discountMinor,
            // Promotion snapshot (ADR-0051): why this charge was what it was. The ids are comma-joined
            // (null when none applied) so a past order can be explained without re-running the evaluator.
            PromotionDiscountMinor = promotionOutcome.DiscountMinor,
            AppliedPromotionIds = promotionOutcome.AppliedPromotionIds.Count == 0
                ? null
                : string.Join(',', promotionOutcome.AppliedPromotionIds),
            // Snapshot the NAMES too (promo_names): the ids alone stop explaining a historical charge the
            // moment a promotion is renamed or deleted, and "why was this order discounted?" is exactly the
            // question support asks months later. Names are joined in the same order as the ids.
            AppliedPromotionNames = promotionOutcome.AppliedPromotionIds.Count == 0
                ? null
                : string.Join(',', promotionOutcome.AppliedPromotionIds.Select(
                    id => promotionCopies.FirstOrDefault(p => p.PromotionId == id)?.Name ?? "(deleted)")),
            FreeShippingApplied = promotionOutcome.FreeShippingApplied,
            // The code that was actually redeemed (ADR-0052) — null when it lost to a better promotion.
            CouponCode = couponReserved ? couponPromotion?.Code : null,
            // Ordering owns storefront tax (ADR-0008 projection); Payments' flat-rate seam is unused here.
            TaxMinor = taxMinor,
            // The strategy's facts (ADR-0063 P1), verbatim: Σ line tax + shipping tax == TaxMinor by construction.
            ShippingTaxCategory = tax.Shipping.Category,
            ShippingTaxRateBps = tax.Shipping.RateBps,
            ShippingTaxableBaseMinor = tax.Shipping.TaxableBaseMinor,
            ShippingTaxMinor = tax.Shipping.TaxMinor,
            ShippingExemptionReason = tax.Shipping.ExemptionReason,
            TaxScheme = tax.Scheme,
            TaxInclusive = tax.TaxInclusive,
            TaxJurisdiction = storefrontCopy.TaxJurisdiction,
            TaxDestinationCountry = taxDestination,
            // Payments charges exactly NetMinor of the authorization (it never adds tax of its own).
            GrossMinor = netMinor,
            Currency = currency,
            // PaymentIntentId stays empty until Payments answers (ADR-0074).
            IdempotencyKey = checkoutKey,
            CartId = cart.Id,
            AuthorizePaymentJson = JsonSerializer.Serialize(authorizeMessage),
            PaymentOption = paymentOption,
            PaymentInstrumentSummary = paymentInstrumentSummary,
            PaymentProvider = "Stripe",
            CampaignRef = request.CampaignRef,
            ShipName = request.ShippingAddress.Name,
            ShipLine1 = request.ShippingAddress.Line1,
            ShipCity = request.ShippingAddress.City,
            ShipRegion = string.IsNullOrWhiteSpace(request.ShippingAddress.Region) ? null : request.ShippingAddress.Region.Trim(),
            ShipPostcode = request.ShippingAddress.Postcode,
            ShipCountry = request.ShippingAddress.Country,
            BillName = billTo.Name,
            BillLine1 = billTo.Line1,
            BillCity = billTo.City,
            BillRegion = billTo.Region,
            BillPostcode = billTo.Postcode,
            BillCountry = billTo.Country,
            BuyerCompanyName = buyer?.CompanyName,
            BuyerTaxId = buyer?.TaxId,
            BuyerTaxIdScheme = buyer?.TaxIdScheme,
            BuyerTaxIdJurisdiction = buyer?.TaxIdJurisdiction,
            CollectAtWarehouse = request.CollectAtWarehouse,
            WarehouseName = collectWarehouse?.Name,
            WarehouseLine1 = collectWarehouse?.Line1,
            WarehouseCity = collectWarehouse?.City,
            WarehousePostcode = collectWarehouse?.Postcode,
            WarehouseCountry = collectWarehouse?.CountryCode,
            CreatedAt = StoredTime.Of(now), // what Postgres will hold (StoredTime): the in-memory attempt == its row
            Lines = cart.Items.Select((i, index) =>
            {
                var offer = lineOffers[index];
                return new CheckoutAttemptLine
                {
                    Id = Guid.CreateVersion7(),
                    CheckoutAttemptId = orderId,
                    ProductId = i.ProductId,
                    VariantId = i.VariantId,
                    VariantSku = i.VariantSku,
                    Title = i.Title,
                    UnitPriceMinor = i.UnitPriceMinor,
                    // The promotion allocation for THIS line (largest remainder; the vector sums to
                    // PromotionDiscountMinor exactly). The storefront-wide discount stays at the order level.
                    DiscountMinor = promotionOutcome.LineDiscountsMinor[index],
                    // The slice of that which rides a subscription's RENEWALS (ADR-0057) — only promotions
                    // flagged AppliesToRenewals. Recorded on every line (0 for one-time ones) so the price
                    // of a renewal is fixed by the terms the shopper actually bought under, not re-derived
                    // later from promotions that may since have changed or expired.
                    RenewalDiscountMinor = promotionOutcome.RenewalLineDiscountsMinor[index],
                    Quantity = i.Quantity,
                    FulfilmentType = offer?.FulfilmentType ?? FulfilmentType.Unassigned,
                    SupplierId = offer?.SupplierId,
                    BillingMode = offer?.BillingMode ?? BillingMode.OneTime,
                    BillingPeriod = offer?.BillingPeriod ?? BillingPeriod.Once,
                    // Cost of the SAME offer — in the order's currency by construction (coverage is per currency).
                    SupplierUnitCostMinor = offer?.SupplierCostMinor ?? 0,
                    TaxCategory = tax.Lines[index].Category,
                    TaxRateBps = tax.Lines[index].RateBps,
                    TaxableBaseMinor = tax.Lines[index].TaxableBaseMinor,
                    TaxMinor = tax.Lines[index].TaxMinor,
                    ExemptionReason = tax.Lines[index].ExemptionReason,
                    TaxDestinationCountry = LineTaxDestination(index),
                };
            }).ToList(),
        };
        db.CheckoutAttempts.Add(attempt);

        // Record the checkout BEFORE any money can move (ADR-0074, audit F23/F14): the attempt, the saga's start (outbox)
        // and the cart clear commit in ONE transaction, and only then is Payments asked to authorize. A saved card is
        // charged the moment Payments asks the PSP, so whatever happens next — a timeout, a crash, a lost response — the
        // charge always lands on a recorded order whose saga confirms it, or cancels it when the payment window runs out.
        // The intent id is not known yet (CartSubmitted's PaymentIntentId is empty); checkout fills it in below.
        await publisher.Publish(new CartSubmitted(orderId, string.Empty, netMinor, currency, attempt.Email), ct);
        db.CartItems.RemoveRange(cart.Items);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (CheckoutCartLock.IsCartTakenConflict(ex))
        {
            // The lock makes this a backstop: the cart's lines were deleted under us (another checkout, or the shopper
            // emptying the cart) or this key was just used. Nothing of THIS request committed, so nothing can be charged.
            db.ChangeTracker.Clear();
            if (couponReserved)
            {
                await redemptions.ReleaseAsync(orderId, now, ct);
            }

            if (stockHeld)
            {
                await AbandonStockAsync(db, publisher, orderId, tenantId, "checkout lost the race for its cart", ct);
            }

            await cartLock.ReleaseAsync();
            if (checkoutKey is not null && await FindKeyedAttemptAsync(db, cart.Id, checkoutKey, ct) is { } winner)
            {
                return await ReattachAsync(winner, http, db, authorize, scopes, time, logger, ct);
            }

            return OrderingProblems.CheckoutRefused(CheckoutBlock.CheckoutInProgress, CheckoutInProgressDetail);
        }

        await cartLock.ReleaseAsync();
        return await AuthorizeAttemptAsync(attempt, authorizeMessage, replayed: false, http, db, authorize, scopes, time, logger, ct);
    }

    /// <summary>
    /// Give up a stock hold for a checkout that will not be recorded (ADR-0078): <see cref="ReleaseStock"/> through the
    /// outbox. Fulfillment releases it, or leaves a tombstone if the reservation hasn't landed yet so a late one is refused.
    /// </summary>
    private static async Task AbandonStockAsync(
        OrderingDbContext db, IPublishEndpoint publisher, Guid orderId, Guid tenantId, string reason, CancellationToken ct)
    {
        await publisher.Publish(new ReleaseStock(orderId, tenantId, reason), ct);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// 409 <see cref="CheckoutBlock.OutOfStock"/> (ADR-0078): the detail names the short items in the shopper's terms, and
    /// the <c>shortages</c> extension lists each one (product, variant, title, requested, available) for a client to mark.
    /// </summary>
    public static ProblemHttpResult OutOfStockRefused(IReadOnlyList<StockShortage> shortages, IReadOnlyList<CartItem> items)
    {
        string TitleOf(StockShortage s) =>
            items.FirstOrDefault(i => i.ProductId == s.ProductId && StockVariant(i.VariantId) == s.VariantId)?.Title ?? "An item";
        var detail = shortages.Count == 0
            ? "This checkout can no longer hold stock. Review your cart and check out again."
            : string.Join(" ", shortages.Select(s => s.Available <= 0
                ? $"{TitleOf(s)} is out of stock."
                : $"Only {s.Available} of {TitleOf(s)} left in stock (you asked for {s.Requested})."))
              + " Update your cart and check out again.";
        return OrderingProblems.CheckoutRefused(CheckoutBlock.OutOfStock, detail, new Dictionary<string, object?>
        {
            ["shortages"] = shortages.Select(s => new Dictionary<string, object?>
            {
                ["productId"] = s.ProductId,
                ["variantId"] = s.VariantId,
                ["title"] = TitleOf(s),
                ["requested"] = s.Requested,
                ["available"] = s.Available,
            }).ToList(),
        });
    }

    /// <summary>The variant Fulfillment keeps stock under: a single-SKU product's synthetic default variant (empty id) is null.</summary>
    private static Guid? StockVariant(Guid? variantId) => variantId == Guid.Empty ? null : variantId;

    private const string CheckoutInProgressDetail =
        "This cart was just checked out by another request. Check your orders before checking out again.";

    /// <summary>The checkout this cart already started with <paramref name="key"/>, if any (ADR-0074).</summary>
    private static Task<CheckoutAttempt?> FindKeyedAttemptAsync(OrderingDbContext db, Guid cartId, string key, CancellationToken ct) =>
        db.CheckoutAttempts.SingleOrDefaultAsync(a => a.CartId == cartId && a.IdempotencyKey == key, ct);

    /// <summary>
    /// A retry with a key the cart already used (ADR-0074): re-send the attempt's stored authorization while it awaits
    /// payment (Payments finds its Payment by order id and re-uses the intent — never a second charge), answer a placed
    /// order with its own result again, and refuse a cancelled or stale one as closed (the key is spent).
    /// </summary>
    private static async Task<Results<Created<CheckoutResponse>, ProblemHttpResult>> ReattachAsync(
        CheckoutAttempt attempt,
        HttpContext http,
        OrderingDbContext db,
        IRequestClient<AuthorizePayment> authorize,
        IServiceScopeFactory scopes,
        TimeProvider time,
        ILogger logger,
        CancellationToken ct)
    {
        var decision = CheckoutIdempotency.Decide(attempt, time.GetUtcNow());
        logger.LogInformation(
            "Checkout retry with a used Idempotency-Key re-attaches to order {OrderId} ({AttemptStatus}): {Decision}",
            attempt.Id, attempt.Status, decision);
        switch (decision)
        {
            case CheckoutReattach.Replay:
                http.Response.Headers[IdempotentReplayedHeader] = "true";
                return TypedResults.Created($"/orders/{attempt.Id}", ResponseFor(attempt, clientSecret: null));
            case CheckoutReattach.Authorize when attempt.AuthorizePaymentJson is not null:
                var message = JsonSerializer.Deserialize<AuthorizePayment>(attempt.AuthorizePaymentJson)!;
                return await AuthorizeAttemptAsync(attempt, message, replayed: true, http, db, authorize, scopes, time, logger, ct);
            default:
                return OrderingProblems.CheckoutRefused(
                    CheckoutBlock.CheckoutClosed,
                    "This checkout is closed — it was cancelled or has expired. Review your cart and check out again.",
                    new Dictionary<string, object?> { ["orderId"] = attempt.Id, ["attemptStatus"] = (int)attempt.Status });
        }
    }

    /// <summary>The response header a re-attached checkout carries (the body is the first answer's, ADR-0074).</summary>
    public const string IdempotentReplayedHeader = "Idempotent-Replayed";

    /// <summary>
    /// Asks Payments to authorize a RECORDED attempt (ADR-0074) and answers the shopper. Payments is idempotent on the order
    /// id (its Payment row, and the PSP key = the order id), so this is safe to run again for the same attempt — which is
    /// exactly what a retry does.
    /// </summary>
    private static async Task<Results<Created<CheckoutResponse>, ProblemHttpResult>> AuthorizeAttemptAsync(
        CheckoutAttempt attempt,
        AuthorizePayment message,
        bool replayed,
        HttpContext http,
        OrderingDbContext db,
        IRequestClient<AuthorizePayment> authorize,
        IServiceScopeFactory scopes,
        TimeProvider time,
        ILogger logger,
        CancellationToken ct)
    {
        AuthorizePaymentResult intent;
        try
        {
            intent = (await authorize.GetResponse<AuthorizePaymentResult>(message, ct)).Message;
        }
        catch (RequestTimeoutException)
        {
            // NOT "nothing was booked": the attempt, its saga and the cart clear are committed, and Payments may have charged
            // (a saved card is charged as Payments asks the PSP) or may still. Retrying with the SAME key re-attaches to this
            // order; without a key the order is still placed if the payment goes through. The coupon hold stays with the
            // order — the saga releases it if the checkout is cancelled.
            logger.LogWarning("Checkout {OrderId}: Payments did not answer the authorization in time; the client may retry with its Idempotency-Key", attempt.Id);
            http.Response.Headers.RetryAfter = "2";
            return OrderingProblems.CheckoutRefused(
                CheckoutBlock.PaymentUnavailable,
                attempt.IdempotencyKey is not null
                    ? "Payment is taking longer than expected. Your order may already be placed — submit again to continue; you will not be charged twice."
                    : "Payment is taking longer than expected. Your order may already be placed — check your orders before checking out again.",
                new Dictionary<string, object?> { ["orderId"] = attempt.Id, ["retryable"] = attempt.IdempotencyKey is not null });
        }
        catch (RequestFaultException ex)
        {
            // Payments refused the authorization (a declined saved card, no settling account, …). End this checkout now —
            // cancel it through its saga, give the coupon hold and the cart back — so the shopper can try again with a new
            // key. (Should a PSP ever have charged despite the fault, that payment belongs to a cancelled order: the
            // orphan-payment refund of audit WP A6 covers it.)
            logger.LogWarning(
                "Checkout {OrderId}: Payments refused the authorization ({Fault}); cancelling the checkout and restoring the cart",
                attempt.Id, ex.Fault?.Exceptions.FirstOrDefault()?.ExceptionType ?? ex.Message);
            await CancelUnauthorizedAttemptAsync(attempt.Id, scopes, time, ct);
            return OrderingProblems.CheckoutRefused(
                CheckoutBlock.PaymentNotAuthorized,
                "The payment could not be authorized. Your cart is unchanged — check out again, perhaps with another payment method.",
                new Dictionary<string, object?> { ["orderId"] = attempt.Id });
        }

        if (attempt.PaymentIntentId != intent.PaymentIntentId)
        {
            // Fill in the intent where it is still missing — the attempt, and the order should the payment already have
            // confirmed it (a fast webhook can beat this response). A column fill-in, so no row version is involved.
            await db.CheckoutAttempts
                .Where(a => a.Id == attempt.Id && a.PaymentIntentId == string.Empty)
                .ExecuteUpdateAsync(u => u.SetProperty(a => a.PaymentIntentId, intent.PaymentIntentId), ct);
            await db.Orders
                .Where(o => o.Id == attempt.Id && (o.PaymentIntentId == null || o.PaymentIntentId == string.Empty))
                .ExecuteUpdateAsync(u => u.SetProperty(o => o.PaymentIntentId, intent.PaymentIntentId), ct);
            attempt.PaymentIntentId = intent.PaymentIntentId;
        }

        if (replayed)
        {
            http.Response.Headers[IdempotentReplayedHeader] = "true";
        }

        return TypedResults.Created($"/orders/{attempt.Id}", ResponseFor(attempt, intent.ClientSecret));
    }

    /// <summary>The 201 body of a checkout, from its attempt — the same for the first answer and every re-attached one.</summary>
    private static CheckoutResponse ResponseFor(CheckoutAttempt attempt, string? clientSecret) => new(
        attempt.Id, clientSecret, attempt.NetMinor, attempt.DiscountMinor, attempt.ShippingMinor, attempt.TaxMinor,
        attempt.GrossMinor, attempt.Currency, null, attempt.FreeShippingApplied,
        string.IsNullOrEmpty(attempt.AppliedPromotionIds)
            ? []
            : attempt.AppliedPromotionIds.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(Guid.Parse).ToList(),
        attempt.CouponCode);

    /// <summary>
    /// Ends a checkout Payments refused to authorize (ADR-0074), in its own scope (a fresh outbox): the attempt is
    /// cancelled, its saga told (→ <c>OrderCancelled</c>), the coupon hold released and — when the cart is still empty —
    /// the attempt's lines put back in the cart. A no-op for an attempt the saga already moved on.
    /// </summary>
    private static async Task CancelUnauthorizedAttemptAsync(Guid attemptId, IServiceScopeFactory scopes, TimeProvider time, CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderingDbContext>();
        var publisher = scope.ServiceProvider.GetRequiredService<IPublishEndpoint>();
        var redemptions = scope.ServiceProvider.GetRequiredService<PromotionRedemptionService>();
        var now = time.GetUtcNow();

        var attempt = await db.CheckoutAttempts.Include(a => a.Lines).SingleOrDefaultAsync(a => a.Id == attemptId, ct);
        if (attempt is null || attempt.Status != CheckoutAttemptStatus.AwaitingPayment)
        {
            return;
        }

        attempt.Status = CheckoutAttemptStatus.Cancelled;
        if (attempt.CartId is { } cartId
            && await db.Carts.Include(c => c.Items).SingleOrDefaultAsync(c => c.Id == cartId, ct) is { Items.Count: 0 } cart)
        {
            var productIds = attempt.Lines.Select(l => l.ProductId).Distinct().ToList();
            var products = await db.ProductCopies.AsNoTracking()
                .Where(p => productIds.Contains(p.ProductId))
                .ToDictionaryAsync(p => p.ProductId, ct);
            foreach (var line in attempt.Lines)
            {
                var product = products.GetValueOrDefault(line.ProductId);
                db.CartItems.Add(new CartItem
                {
                    Id = Guid.CreateVersion7(),
                    CartId = cart.Id,
                    ProductId = line.ProductId,
                    VariantId = line.VariantId,
                    VariantSku = line.VariantSku,
                    Slug = product?.Slug ?? string.Empty,
                    Title = line.Title,
                    ImageUrl = product?.ImageUrl,
                    UnitPriceMinor = line.UnitPriceMinor,
                    Currency = attempt.Currency,
                    Quantity = line.Quantity,
                });
            }

            cart.UpdatedAt = now;
        }

        await publisher.Publish(new CheckoutAuthorizationFailed(attempt.Id), ct);
        await db.SaveChangesAsync(ct);
        await redemptions.ReleaseAsync(attempt.Id, now, ct);
    }

    // Every refusal above answers as RFC 9457 problem+json via OrderingProblems (api.md §4): `detail` is the
    // shopper-facing text (for the ADR-0059 gates identical to GET /cart/summary's CheckoutBlockedReason) and
    // the numeric `checkoutBlock` extension says which refusal it is, so a client never parses text. A coupon
    // refusal also carries the numeric CouponStatus — the same one the preview returns, which the storefront
    // maps to its localized checkout.coupon.* message — and the code the shopper typed.
    private static ProblemHttpResult CouponRefused(CouponStatus status, string? code) =>
        OrderingProblems.CheckoutRefused(CheckoutBlock.CouponRefused, CouponMessages.For(status, code), new Dictionary<string, object?>
        {
            ["couponStatus"] = (int)status,
            ["couponCode"] = code,
        });

    /// <summary>The bill-to address (defaulting to the ship-to address) and the validated business block, if any.</summary>
    public static (BillToAddress BillTo, BusinessBuyer? Buyer) ResolveBuyerIdentity(CheckoutRequest request)
    {
        var shipTo = ToBillTo(request.ShippingAddress);
        var billTo = BuyerIdentity.ResolveBillTo(shipTo, request.BillingAddress is { } billing ? ToBillTo(billing) : null);
        var buyer = request.Buyer is { } b
            ? BuyerIdentity.Resolve(b.CompanyName, b.TaxId, b.TaxIdScheme, b.TaxIdJurisdiction, billTo)
            : null;
        return (billTo, buyer);
    }

    private static BillToAddress ToBillTo(AddressRequest address) =>
        new(address.Name, address.Line1, address.City, address.Region, address.Postcode, address.Country);

    /// <summary>
    /// The request field a <see cref="BuyerIdentityException"/> is about, as the client spelled it (camelCase JSON
    /// path) — what the 400's <c>errors</c> key and <c>field</c> extension say.
    /// </summary>
    public static string BuyerFieldPath(string field) => field switch
    {
        BuyerIdentity.CompanyNameField => "buyer.companyName",
        BuyerIdentity.TaxIdField => "buyer.taxId",
        BuyerIdentity.TaxIdSchemeField => "buyer.taxIdScheme",
        BuyerIdentity.TaxIdJurisdictionField => "buyer.taxIdJurisdiction",
        BuyerIdentity.BillingAddressField => "billingAddress",
        _ => "buyer",
    };

    // 400 problem+json in the checkout's shape (checkoutBlock = InvalidBuyerIdentity) plus the field at fault, both
    // as `field` and as a ValidationProblemDetails-style `errors` dictionary, so a client can mark the input.
    private static ProblemHttpResult BuyerIdentityRefused(BuyerIdentityException ex)
    {
        var field = BuyerFieldPath(ex.Field);
        return OrderingProblems.CheckoutRefused(CheckoutBlock.InvalidBuyerIdentity, ex.Message, new Dictionary<string, object?>
        {
            ["field"] = field,
            ["errors"] = new Dictionary<string, string[]> { [field] = [ex.Message] },
        });
    }

    // Shared with GET /cart/summary (CartShipping): the preview must answer "does this cart pay shipping?"
    // exactly as the charge does, or a free-shipping promotion is worth a different amount in each.
    private static bool LineRequiresShipping(OfferCopy? offer, ProductTypeShippingPolicyCopy? policy) =>
        CartShipping.LineRequiresShipping(offer, policy);

    private static string NormalizePaymentOption(string? option)
    {
        var normalized = (option ?? "CreditCard").Trim();
        return normalized switch
        {
            // Pass through every method Payments knows how to route (PaymentMethodKindMapper / ADR-0039):
            // wallets settle through the card PSP, while PayPal / Afterpay / Polar are standalone PSPs and
            // must reach Payments as-is — dropping them to CreditCard mis-settled them to the card acquirer.
            "Stripe" or "CreditCard" or "ApplePay" or "GooglePay" or "PayPal" or "Afterpay" or "Polar" => normalized,
            _ => "CreditCard",
        };
    }

    private static string? PaymentInstrumentSummary(string option, string? summary)
    {
        var value = string.IsNullOrWhiteSpace(summary) ? option : summary.Trim();
        return value.Length <= 120 ? value : value[..120];
    }
}

public record AddressRequest(
    [property: Required] string Name,
    [property: Required] string Line1,
    [property: Required] string City,
    [property: Required] string Postcode,
    [property: Required, StringLength(2, MinimumLength = 2)] string Country,
    // Sub-national region (state/province/county/…); optional — not every country's address has one.
    [property: StringLength(120)] string? Region = null);

public record CheckoutRequest(
    [property: Required, EmailAddress] string Email,
    [property: Required] AddressRequest ShippingAddress,
    string? CampaignRef = null,
    Guid? SavedPaymentMethodId = null,
    bool SavePaymentMethod = false,
    string? PaymentOption = null,
    string? PaymentInstrumentSummary = null,
    // Informational only (ADR-0071): the service and expiry come from the recorded quote, never from these.
    string? SelectedShippingService = null,
    // OBSOLETE (ADR-0071): a client shipping amount is never charged. Sent WITHOUT a quote id it is refused (400
    // InvalidShippingSelection); sent with one it is ignored.
    long? SelectedShippingAmountMinor = null,
    DateTimeOffset? SelectedShippingExpiresAt = null,
    // "Collect at warehouse" (mt4 / ADR-0028): collect from the fulfilling supplier's warehouse instead of
    // carrier delivery — zero shipping, no carrier. Requires an eligible Warehouse-fulfilment line.
    bool CollectAtWarehouse = false,
    // The active storefront (phase 2) — a HINT (ADR-0072). The gateway derives the trusted X-3C-Storefront-Id from
    // the host, which can't distinguish path-based demo storefronts, so the first-party storefront app also sends
    // it here. A real gateway header always wins (a disagreeing hint is ignored); the hint is used only when the
    // gateway resolved no store, and must still be a live storefront of this tenant (else 400 checkoutBlock 21/11).
    Guid? StorefrontId = null,
    // The coupon code the shopper entered (ADR-0052). Null/blank = no coupon. Matched case-insensitively
    // against the tenant's code-gated promotions; a code that does not apply is a 400 naming the reason.
    string? CouponCode = null,
    // The bill-to address (ADR-0063 P3). Null = bill to the shipping address, which is then persisted as the
    // bill-to — every order placed since P3 has one.
    AddressRequest? BillingAddress = null,
    // The optional business-purchase block (ADR-0063 P3). Null = a consumer purchase. Never changes the charge.
    BuyerRequest? Buyer = null,
    // The shopper's selected shipping rate (ADR-0071): the quoteId Fulfillment's POST /shipping/quote returned for it.
    // Checkout charges the amount Fulfillment recorded for this quote. Null = the currency's flat fallback.
    Guid? SelectedShippingQuoteId = null);

/// <summary>
/// "Business purchase" at checkout (ADR-0063 P3, § 8): the buying company's name and, optionally, its tax ID with
/// the register it belongs to. <see cref="TaxIdScheme"/> crosses HTTP as a NUMBER (the shared contract enum).
/// <see cref="TaxIdJurisdiction"/> is needed only for a US state sales-tax ID (<c>US-CA</c>), and defaults to the
/// state of a US bill-to address. Validated by <see cref="BuyerIdentity"/>; a refusal is a 400 naming the field.
/// </summary>
public record BuyerRequest(
    string? CompanyName,
    string? TaxId = null,
    TaxIdScheme? TaxIdScheme = null,
    string? TaxIdJurisdiction = null);

// Positional record: NEW FIELDS MUST BE APPENDED WITH DEFAULTS, or every call site and the storefront
// client break. FreeShippingApplied / AppliedPromotionIds are the threshold-promotion outcome (ADR-0051).
public record CheckoutResponse(
    Guid OrderId, string? ClientSecret, long NetMinor, long DiscountMinor, long ShippingMinor, long TaxMinor,
    long GrossMinor, string Currency, string? Message,
    bool FreeShippingApplied = false, IReadOnlyList<Guid>? AppliedPromotionIds = null,
    // The coupon code actually redeemed on this order (ADR-0052), or null when none was. Appended with a
    // default like every other field here.
    string? CouponCode = null);
