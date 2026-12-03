using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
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

namespace ThreeCommerce.Ordering.Api.Endpoints;

public static class CheckoutEndpoints
{
    /// <summary>How long checkout waits for Fulfillment to resolve the selected shipping quote (ADR-0071).</summary>
    private static readonly RequestTimeout ShippingQuoteTimeout = RequestTimeout.After(s: 10);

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
    /// 400 for a cart/request the shopper must change, 409 on catalog price drift, 503 when Payments times out.
    /// </summary>
    private static async Task<Results<Created<CheckoutResponse>, ProblemHttpResult>> Checkout(
        CheckoutRequest request,
        HttpContext http,
        CartService carts,
        OrderingDbContext db,
        IRequestClient<AuthorizePayment> authorize,
        IRequestClient<ResolveShippingQuote> shippingQuotes,
        IPublishEndpoint publisher,
        PromotionRedemptionService redemptions,
        TimeProvider time,
        IConfiguration config,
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

        var userId = CartEndpoints.UserId(http.User);
        var cartKey = CartEndpoints.EnsureCartKey(http);
        var cart = await carts.GetOrCreateAsync(userId, cartKey, ct);

        if (cart.Items.Count == 0)
        {
            return OrderingProblems.CheckoutRefused(CheckoutBlock.CartEmpty, "Cart is empty.");
        }

        // Resolve tenant + storefront + the offer read model UP FRONT: an active, in-window offer for this
        // storefront (offer-as-price, ADR-0028) sets the CHARGED price, so it must be known before prices are
        // revalidated below. The storefront also gates shipping and rides AuthorizePayment for attribution.
        var checkoutTenantId = HeaderGuid(http, "X-3C-Tenant-Id") ?? Guid.Parse("00000000-0000-0000-0000-000000000001");
        var tenantId = checkoutTenantId;
        // The first-party storefront app resolves the exact active store and sends it in the body, so it
        // wins for attribution; the gateway's host-derived header is only a fallback (it collapses all
        // path-based demo stores to one configured default), then the tenant default.
        var storefrontId = request.StorefrontId ?? HeaderGuid(http, "X-3C-Storefront-Id") ?? tenantId;

        // Every order must belong to a real storefront (rev_5). The gateway stamps its synthetic
        // DefaultStorefrontId when a request carries no resolvable store context (no /{slug}, no
        // domain) — that is not a real storefront (no published catalog, no ledger accounts), so
        // reject rather than book an orphan order that lands on the shared revenue.sales /
        // liability.tax_collected accounts. The first-party app always sends the active store.
        var defaultStorefrontId = Guid.TryParse(config["Tenancy:DefaultStorefrontId"], out var d)
            ? d
            : Guid.Parse("00000000-0000-0000-0000-000000000101");
        if (storefrontId == defaultStorefrontId)
        {
            return OrderingProblems.CheckoutRefused(
                CheckoutBlock.StorefrontRequired, "A storefront is required to check out — no store context was resolved.");
        }

        var currency = cart.Items[0].Currency;
        // Carts are single-currency (guarded at add + merge); reject legacy/mixed data instead of
        // summing unlike units into a wrong charge.
        if (cart.Items.Any(i => !string.Equals(i.Currency, currency, StringComparison.OrdinalIgnoreCase)))
        {
            return OrderingProblems.CheckoutRefused(
                CheckoutBlock.MixedCurrencyCart, "Cart contains items in different currencies; empty it and re-add items.");
        }

        // THIS storefront's projected config (ADR-0008): its currency gates the cart here, and the same copy
        // later drives the ship-to allowlist, the storefront-wide discount and tax. Fetch the entity (not a
        // .Select of a property) so EF applies the ShipToCountries value converter on materialization — a
        // projected converted collection comes back empty.
        var storefrontCopy = await db.StorefrontTaxCopies.AsNoTracking()
            .FirstOrDefaultAsync(t => t.StorefrontId == storefrontId, ct);

        // An order's currency IS its storefront's currency (ADR-0038 storefront ↔ currency 1:1; ADR-0045
        // books the sale to that store's own ledger accounts). The cart cookie is shared by every store on a
        // host, so a cart filled on the EUR store can reach the AUD store's checkout — that used to book a
        // EUR order to an AUD store. Refuse it before anything is priced or authorized (ADR-0059). A
        // storefront with no projected copy has no known currency and keeps the historical behaviour.
        if (CheckoutGate.MismatchedCurrency(cart.Items.Select(i => i.Currency), storefrontCopy) is { } wrongCurrency)
        {
            return OrderingProblems.CheckoutRefused(CheckoutBlock.CurrencyMismatch, CheckoutGate.CurrencyMismatchMessage(wrongCurrency, storefrontCopy!.Currency));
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
        foreach (var item in cart.Items)
        {
            var original = item.UnitPriceMinor;
            var current = item.VariantId is { } variantId
                ? await db.ProductVariantCopies.Include(v => v.Prices).FirstOrDefaultAsync(v => v.VariantId == variantId, ct)
                : null;
            // Revalidate against the tenant's current price in the cart item's currency (per-currency pricing).
            var catalogPrice = current?.PriceInCurrency(item.Currency) ?? (await db.ProductCopies.FindAsync([item.ProductId], ct))?.MinPriceMinor;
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
        }

        // Ship-to allowlist (cross-border guardrail): reject a destination the storefront doesn't serve
        // BEFORE authorizing any payment. Empty allowlist / no projected config = ships worldwide.
        // storefrontId + storefrontCopy are resolved up front (above) — reuse them here.
        var shipToCountry = request.ShippingAddress.Country.Trim().ToUpperInvariant();
        if (storefrontCopy is { ShipToCountries.Count: > 0 } && !storefrontCopy.ShipToCountries.Contains(shipToCountry))
        {
            return OrderingProblems.CheckoutRefused(
                CheckoutBlock.ShipToNotServed, $"This storefront does not ship to {shipToCountry}.",
                new Dictionary<string, object?> { ["shipToCountry"] = shipToCountry });
        }

        // Per-product, per-country ship rules (projected from Catalog via ProductUpserted, ADR-0008).
        // Load the copies as entities (not a .Select of the property) so EF applies the jsonb ShipRules
        // value converter on materialization — a projected converted collection comes back empty.
        // cartProductIds is computed up front (reused for the offer read model) — reuse it here.
        var ruleCopies = await db.ProductCopies.AsNoTracking()
            .Where(p => cartProductIds.Contains(p.ProductId))
            .ToListAsync(ct);
        ProductShipRule? RuleFor(Guid productId) =>
            ruleCopies.FirstOrDefault(c => c.ProductId == productId)?.RuleFor(shipToCountry);

        var subtotal = cart.Items.Sum(i => i.UnitPriceMinor * i.Quantity);
        // Shipping is waived only when EVERY line's resolved rule marks shipping already covered.
        var allShippingCovered = cart.Items.All(i => RuleFor(i.ProductId)?.ShippingCovered == true);

        // Storefront-wide discount (rev_disc): a per-storefront percentage deducted from the ITEMS' subtotal
        // only — never shipping, never tax — applied AFTER the per-line offer/catalog price resolved above
        // (it rides on whatever the shopper was charged per line). Basis points come from the same projected
        // StorefrontTaxCopy (by storefront id) fetched for the ship-to gate. Capped at the subtotal so the
        // discount can never exceed the goods value (nor turn the order negative), matching PricingEngine.
        var discountBps = storefrontCopy?.DiscountBasisPoints ?? 0;
        // It is combined with the promotion discount (ADR-0051) only AFTER shipping is final — see below.
        var storefrontDiscountMinor = discountBps > 0
            ? (long)Math.Round(subtotal * discountBps / 10000.0, MidpointRounding.AwayFromZero)
            : 0L;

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
                    quote, storefrontId, currency, shipToCountry, request.ShippingAddress.Postcode, now);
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
        //
        // NOT LIVE = NOT SELLING. A projected copy whose storefront is Draft/Paused/Archived (IsLive
        // false — Catalog sets it from Active/Preview) is refused outright rather than silently charging
        // zero tax: the old query filtered `IsLive`, so a paused store never contributed a rate, and
        // quietly under-collecting tax on a sale nobody meant to make is the worse of the two failures.
        // A storefront with NO projected copy at all keeps the historical no-tax fallback — that is the
        // tenant-default context, not a store that was switched off.
        if (storefrontCopy is { IsLive: false })
        {
            return OrderingProblems.CheckoutRefused(CheckoutBlock.StorefrontNotOpen, "This storefront is not currently open for orders.");
        }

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
        var ossTax = OssTaxShares.Of(tax, storefrontCopy?.TaxJurisdiction, shipToCountry);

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
        var idempotencyKey = orderId.ToString();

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
        // gates), so a rejected checkout can never strand a hold; the authorize-failure path below
        // releases it, and the saga releases it on cancellation / payment failure / checkout expiry.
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

        AuthorizePaymentResult intent;
        try
        {
            var response = await authorize.GetResponse<AuthorizePaymentResult>(
                new AuthorizePayment(orderId, netMinor, currency, idempotencyKey, userId, request.SavedPaymentMethodId, request.SavePaymentMethod, request.ShippingAddress.Country, paymentOption, storefrontId, taxMinor, shippingMinor, TenantId: tenantId,
                    OssTax: ossTax.Count == 0 ? null : ossTax.Select(s => new OssTaxDestination(s.Country, s.TaxMinor)).ToArray()), ct);
            intent = response.Message;
        }
        catch (RequestTimeoutException)
        {
            // No saga will ever start for this order, so nothing else would give the hold back.
            if (couponReserved)
            {
                await redemptions.ReleaseAsync(orderId, now, ct);
            }

            // 503, not 400: the shopper's request was fine — Payments did not answer in time. Nothing was
            // booked (no attempt row, the coupon hold released above), so the client may simply retry.
            return OrderingProblems.CheckoutRefused(CheckoutBlock.PaymentUnavailable, "Payment service unavailable; please retry.");
        }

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
            TaxJurisdiction = storefrontCopy?.TaxJurisdiction ?? string.Empty,
            TaxDestinationCountry = taxDestination,
            GrossMinor = intent.GrossMinor,
            Currency = currency,
            PaymentIntentId = intent.PaymentIntentId,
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

        // Start the saga; clearing the cart and publishing commit in one transaction (outbox).
        await publisher.Publish(new CartSubmitted(orderId, intent.PaymentIntentId, intent.GrossMinor, currency, attempt.Email), ct);
        db.CartItems.RemoveRange(cart.Items);
        await db.SaveChangesAsync(ct);

        return TypedResults.Created($"/orders/{orderId}", new CheckoutResponse(
            orderId, intent.ClientSecret, subtotal, discountMinor, shippingMinor, taxMinor, intent.GrossMinor, currency, null,
            promotionOutcome.FreeShippingApplied, promotionOutcome.AppliedPromotionIds,
            couponReserved ? couponPromotion?.Code : null));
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

    private static Guid? HeaderGuid(HttpContext http, string name) =>
        Guid.TryParse(http.Request.Headers[name].FirstOrDefault(), out var id) ? id : null;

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
    // The active storefront (phase 2). The gateway derives the trusted X-3C-Storefront-Id from the host,
    // which can't distinguish path-based demo storefronts, so the first-party storefront app also sends
    // it here for per-storefront order/ledger attribution. Header wins when present.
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
