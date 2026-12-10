using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using ThreeCommerce.BuildingBlocks.Contracts.Supply;
using ThreeCommerce.Ordering.Domain;
using ThreeCommerce.Ordering.Infrastructure;

namespace ThreeCommerce.Ordering.Api.Endpoints;

public static class CartEndpoints
{
    public const string CartCookie = "3c_cart";

    /// <summary>Store currency for empty-cart responses (real carts carry the product currency).</summary>
    public static string StoreCurrency { get; set; } = "EUR";

    /// <summary>
    /// Ceiling for the client-supplied preview shipping rate. It is a DISPLAY input only (checkout charges
    /// the quote it validates itself), but it is still clamped so a nonsense value cannot overflow the
    /// benefit arithmetic — 10,000.00 in minor units is far above any real parcel rate.
    /// </summary>
    private const long MaxPreviewShippingMinor = 1_000_000;

    public static IEndpointRouteBuilder MapCart(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/cart").WithTags("Cart");
        group.MapGet("/", GetCart);
        group.MapGet("/summary", GetSummary);
        group.MapPost("/items", AddItem);
        group.MapPut("/items/{productId:guid}", UpdateItem);
        group.MapPut("/items/{productId:guid}/{variantId:guid}", UpdateVariantItem);
        group.MapDelete("/items/{productId:guid}", RemoveItem);
        group.MapDelete("/items/{productId:guid}/{variantId:guid}", RemoveVariantItem);
        return app;
    }

    internal static Guid? UserId(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue("sub"), out var id) ? id : null;

    internal static string EnsureCartKey(HttpContext http)
    {
        if (http.Request.Cookies.TryGetValue(CartCookie, out var key) && key.Length > 0)
        {
            return key;
        }

        key = Guid.CreateVersion7().ToString("N");
        http.Response.Cookies.Append(CartCookie, key, new CookieOptions
        {
            HttpOnly = true,
            SameSite = SameSiteMode.Lax,
            // Secure: the host cookie policy (CookieSecurity, ADR-0082) — always outside Development, never IsHttps.
            MaxAge = TimeSpan.FromDays(30),
            Path = "/",
        });
        return key;
    }

    private static async Task<Ok<CartResponse>> GetCart(
        HttpContext http, CartService carts, CancellationToken ct)
    {
        var key = EnsureCartKey(http);
        var cart = await carts.GetOrCreateAsync(UserId(http.User), key, ct);
        return TypedResults.Ok(ToResponse(cart));
    }

    /// <summary>
    /// The money preview for the current cart — the ONLY place the storefront learns what promotions
    /// apply, so the promotion algorithm is never re-implemented in TypeScript (ADR-0051, "shown ==
    /// charged"). Anonymous and cookie-keyed exactly like <c>GET /cart</c>, which is left untouched
    /// because many callers depend on its shape (and it deliberately returns the ADD-TIME catalog price).
    /// <para>
    /// Every input is resolved the way checkout resolves it: the offer-resolved effective selling price
    /// per line (approval-gated, ADR-0047/0048), the storefront-wide discount from the projected config,
    /// and the SAME shared PromotionEvaluator.
    /// </para>
    /// <para>
    /// Shipping — the one input a preview may not know — is resolved in checkout's own order (ADR-0051):
    /// a cart with no shippable line, or one whose ship rules already cover shipping, pays 0 and is
    /// therefore never ambiguous; otherwise <paramref name="shippingMinor"/> carries the rate the client
    /// quoted from Fulfillment for the shopper's shipping address — the SAME recorded carrier quote checkout charges
    /// by its <c>SelectedShippingQuoteId</c> (ADR-0071). Only a shippable cart with no
    /// address yet leaves the rate unknown, and there the evaluator returns a PROVISIONAL verdict rather
    /// than committing to a winner that could flip. It is never a charge input: shipping is charged from
    /// the quote checkout itself validates, so a client that sends a nonsense rate only mis-informs
    /// itself, and the value is clamped to a sane range before it is scored.
    /// </para>
    /// <para>
    /// <paramref name="couponCode"/> is what the shopper typed (ADR-0052). It is VALIDATED but never
    /// reserved here: a preview must not consume an allowance, so the returned CouponStatus is advisory
    /// and checkout's atomic reservation remains the authority on the usage limits.
    /// </para>
    /// <para>
    /// The storefront is admitted by checkout's own rule (<see cref="StorefrontContext"/>, ADR-0072): the gateway's
    /// real store header wins over <paramref name="storefrontId"/>, which is only a hint, and the store must be a live
    /// storefront of this tenant. A non-empty cart for no, an unknown, a foreign or a closed store is the same 400
    /// problem+json checkout returns (<c>checkoutBlock</c> 4 / 21 / 11) — never priced with another store's offers
    /// or discount, nor with no tax at all.
    /// </para>
    /// </summary>
    private static async Task<Results<Ok<CartSummaryResponse>, ProblemHttpResult>> GetSummary(
        Guid? storefrontId, string? couponCode, long? shippingMinor, string? shipToCountry,
        HttpContext http, CartService carts, OrderingDbContext db,
        PromotionRedemptionService redemptions, TimeProvider time, IConfiguration config, CancellationToken ct)
    {
        var userId = UserId(http.User);
        var cart = await carts.GetOrCreateAsync(userId, EnsureCartKey(http), ct);
        var currency = cart.Items.FirstOrDefault()?.Currency ?? StoreCurrency;
        if (cart.Items.Count == 0)
        {
            return TypedResults.Ok(new CartSummaryResponse(0, 0, 0, 0, false, [], currency));
        }

        // The SAME storefront admission as checkout (ADR-0072): gateway header first, the query id only as a hint,
        // and the store must be a live storefront of this tenant — its projected config (currency gate, ADR-0059,
        // and the storefront-wide discount below) is then never missing.
        var storefront = await StorefrontContext.ResolveAsync(http, storefrontId, db, config, ct);
        if (!storefront.Admitted)
        {
            return OrderingProblems.CheckoutRefused(storefront.Refusal, storefront.Message!);
        }

        var tenantId = storefront.TenantId;
        var storefrontCopy = storefront.Storefront!;
        var storeId = storefrontCopy.StorefrontId;
        var now = time.GetUtcNow();

        // A cart in another currency than this store's is NOT priced as if it were valid: checkout refuses it
        // (400), so promotions, the storefront-wide discount and renewals are meaningless here. Report the
        // block and the store's currency, and the plain add-time subtotal in the cart's own currency.
        if (CheckoutGate.MismatchedCurrency(cart.Items.Select(i => i.Currency), storefrontCopy) is { } wrongCurrency)
        {
            var unpriced = cart.Items.Sum(i => i.UnitPriceMinor * i.Quantity);
            return TypedResults.Ok(new CartSummaryResponse(
                unpriced, 0, 0, unpriced, false, [], currency,
                CheckoutBlock: CheckoutBlock.CurrencyMismatch,
                CheckoutBlockedReason: CheckoutGate.CurrencyMismatchMessage(wrongCurrency, storefrontCopy.Currency),
                StorefrontCurrency: storefrontCopy.Currency));
        }

        // Product sellability (ADR-0079): the facts checkout refuses by — Active, not deleted, published on THIS store,
        // the variant still sold — loaded once; the copies are reused for the ship rules below.
        var sellability = await CartSellability.LoadAsync(db, cart.Items, storeId, ct);
        var unavailableProducts = CartSellability.Unavailable(cart.Items, storeId, sellability);

        var productIds = cart.Items.Select(i => i.ProductId).Distinct().ToList();
        var offerCopies = await db.OfferCopies.AsNoTracking()
            .Where(o => o.TenantId == tenantId && productIds.Contains(o.ProductId))
            .ToListAsync(ct);
        var offerSupplierIds = offerCopies.Select(o => o.SupplierId).Distinct().ToList();
        // DECISION A (ADR-0048): an unapproved supplier's offer must not set a price here either, or the
        // preview would show a price checkout refuses to charge.
        var approvedSupplierIds = (await db.SupplierApprovalCopies.AsNoTracking()
            .Where(x => x.Approved && offerSupplierIds.Contains(x.SupplierId))
            .Select(x => x.SupplierId)
            .ToListAsync(ct)).ToHashSet();

        // Catalog's availability gate, per storefront + currency (ADR-0059) — the same predicate checkout
        // enforces, so a line the preview prices is a line checkout will sell.
        var unavailableLine = cart.Items.FirstOrDefault(i => !OfferResolution.IsSupplyAvailable(
            offerCopies, tenantId, i.ProductId, i.VariantId, storeId, i.Currency, approvedSupplierIds));

        var unpricedLines = new List<CartItem>();
        var lines = cart.Items.Select(i =>
        {
            var offerPrice = OfferResolution.ResolvePricingOffer(
                offerCopies, tenantId, i.ProductId, i.VariantId, storeId, i.Currency, now, approvedSupplierIds)?.PriceMinor;
            // Checkout refuses a line priced neither by an offer nor by the catalogue in this currency (audit F9).
            if (offerPrice is null && CartSellability.CatalogPrice(i, sellability) is null
                && unavailableProducts.All(u => u.Item != i))
            {
                unpricedLines.Add(i);
            }

            return new PromotionLine(i.ProductId, offerPrice ?? i.UnitPriceMinor, i.Quantity);
        }).ToList();

        // Whether a line is RECURRING comes from the same resolver CHECKOUT uses for billing mode
        // (ResolveLineOffer — the priced offer when one sets the price, else the best of the sell gate's
        // storefront + currency set), not from the PRICING resolver alone: that one ignores an offer with no
        // price of its own, which is exactly the shape a subscription offer has when the catalog price stands.
        // Reading billing mode off the priced offer alone would silently show no renewal at all.
        var lineOffers = cart.Items.Select(i => OfferResolution.ResolveLineOffer(
            offerCopies, tenantId, i.ProductId, i.VariantId, storeId, i.Currency, now, approvedSupplierIds)).ToList();
        var subtotalMinor = lines.Sum(l => l.TotalMinor);

        var promotionCopies = await db.PromotionCopies.AsNoTracking()
            .Where(p => p.TenantId == tenantId && p.Active
                && (p.StorefrontId == null || p.StorefrontId == storeId))
            .ToListAsync(ct);
        // Coupon code (ADR-0052): the SAME validation checkout runs, so the shopper learns here — before
        // paying — whether their code applies and, if not, exactly why. The lookup is by (tenant, code)
        // only: a real code aimed at another store must report "wrong storefront", not "unknown code".
        // Redemption counts are read (not reserved) — a preview never consumes an allowance; checkout's
        // atomic reservation is what actually rations the code.
        var enteredCode = CouponValidator.Normalize(couponCode);
        var (_, couponEvaluation) = await redemptions.ResolveCouponAsync(
            enteredCode, tenantId, storeId, currency, lines,
            // A guest has no identity yet (no email is typed at this point), so only a signed-in shopper's
            // per-customer limit can be reported here; checkout, which HAS the email, refuses the rest.
            PromotionRedemption.CustomerKeyFor(userId, null), now, ct);

        // The shipping basis, resolved in checkout's own order so the two agree by construction:
        //   1. no line requires shipping (all digital/service) → the cart pays 0, whatever a carrier says;
        //   2. every line's ship rule for the destination already covers shipping → 0 as well;
        //   3. otherwise the client's quoted rate for the shopper's address, when it has one;
        //   4. otherwise unknown — the evaluator then returns a provisional verdict instead of guessing.
        // Cases 1–2 make a free-shipping reward worth exactly 0, which settles the promotion contest
        // deterministically; the old flat-fallback guess got them wrong in both directions.
        var shippingPolicy = await db.ProductTypeShippingPolicyCopies.AsNoTracking()
            .FirstOrDefaultAsync(p => p.TenantId == tenantId, ct);
        var anyShippable = lineOffers.Any(offer => CartShipping.LineRequiresShipping(offer, shippingPolicy));
        var destination = string.IsNullOrWhiteSpace(shipToCountry)
            ? null
            : shipToCountry.Trim().ToUpperInvariant();
        var allShippingCovered = false;
        // The product copies (loaded as entities by CartSellability, so EF applied the jsonb ShipRules converter).
        var ruleCopies = sellability.Products;
        if (destination is not null)
        {
            allShippingCovered = cart.Items.All(i =>
                ruleCopies.GetValueOrDefault(i.ProductId)?.RuleFor(destination)?.ShippingCovered == true);
        }

        long? shippingBasis = !anyShippable || allShippingCovered
            ? 0
            : shippingMinor is { } quoted ? Math.Clamp(quoted, 0, MaxPreviewShippingMinor) : null;

        // Only a VALID code unlocks its promotion in the evaluation; an invalid one is reported as a reason
        // and otherwise ignored, so the preview shows the price the shopper would actually be charged.
        var preview = PromotionEvaluator.Preview(
            lines, promotionCopies, tenantId, storeId, currency, shippingBasis, now,
            couponEvaluation.IsApplied ? enteredCode : null);
        var outcome = preview.Outcome;

        var discountBps = storefrontCopy.DiscountBasisPoints;
        var storefrontDiscountMinor = StorefrontDiscount.MinorFor(subtotalMinor, discountBps);

        // Same joint cap as checkout: the goods can never be discounted below zero.
        var totalDiscount = Math.Clamp(outcome.DiscountMinor + storefrontDiscountMinor, 0, subtotalMinor);
        var applied = outcome.AppliedPromotionIds
            .Select(id => promotionCopies.First(p => p.PromotionId == id))
            .Select(p => new AppliedPromotionResponse(
                p.PromotionId,
                p.Name,
                // The shopper-facing share of this promotion: its own reward on its own scope base.
                PromotionEvaluator.CandidateFor(
                    lines, p.PromotionId, p.Scope, p.ProductId, p.MinimumAmountMinor, p.MinimumQuantity,
                    p.GrantsFreeShipping, p.PercentOff, p.DiscountAmountMinor, p.Combinable)?.DiscountMinor ?? 0))
            .ToList();

        // What the recurring lines cost from the NEXT period on (ADR-0057): the line value less only the
        // discount that rides renewals, which is what Payments will be told to charge. An introductory
        // promotion and the storefront-wide discount are absent here by construction, so a shopper who is
        // getting a first-period-only deal sees the real ongoing price instead of being surprised by it.
        // Grouped by billing period, because a cart may hold a monthly and a yearly plan at once.
        // TaxAdded (owner decision 2026-10-15, option A): on an exclusive store (US sales tax, ADR-0038) with a
        // non-zero rate, Payments ADDS the storefront's rate in force at each renewal on top of this amount, exactly
        // as checkout adds it to the first period — so the shopper is told "+ tax" rather than shown a figure the
        // card will not be charged. A group whose every line is destination-exempt for the shopper's (known)
        // ship-to renews untaxed, the same ProductShipRule lookup checkout and the subscription snapshot use.
        var taxAddedOnRenewal = storefrontCopy is { TaxInclusive: false, TaxRateBasisPoints: > 0 };
        bool ExemptHere(Guid productId) =>
            destination is not null
            && ruleCopies.GetValueOrDefault(productId)?.RuleFor(destination) is { ChargeDestinationTax: false };
        var renewals = lines
            .Select((line, index) => (Line: line, Offer: lineOffers[index], Index: index))
            .Where(x => x.Offer is { BillingMode: BillingMode.Recurring })
            .GroupBy(x => x.Offer!.BillingPeriod)
            .Select(g => new CartRenewalResponse(
                g.Key,
                g.Sum(x => Math.Max(0, x.Line.TotalMinor - outcome.RenewalLineDiscountsMinor[x.Index])),
                taxAddedOnRenewal && g.Any(x => !ExemptHere(x.Line.ProductId))))
            .OrderBy(r => r.BillingPeriod)
            .ToList();

        // Why checkout would refuse this cart, in checkout's own order: an unsellable product (ADR-0079), a line with no
        // approved supply (ADR-0059), a line with no price in the cart's currency (audit F9).
        var (block, blockedReason) = unavailableProducts.Count > 0
            ? (CheckoutBlock.ProductUnavailable, ProductSellability.CheckoutMessage(unavailableProducts.Select(u => (u.Item.Title, u.Reason))))
            : unavailableLine is not null
                ? (CheckoutBlock.SupplyUnavailable, CheckoutGate.SupplyUnavailableMessage(unavailableLine.Title))
                : unpricedLines.Count > 0
                    ? (CheckoutBlock.NotPricedInCurrency, ProductSellability.NotPricedMessage(unpricedLines.Select(i => i.Title), currency))
                    : (CheckoutBlock.None, (string?)null);

        return TypedResults.Ok(new CartSummaryResponse(
            subtotalMinor, storefrontDiscountMinor, outcome.DiscountMinor,
            subtotalMinor - totalDiscount,
            // A provisional verdict must never render as a decided reward: free shipping is reported as
            // POSSIBLE (via Basis) and the storefront says "may apply at checkout" instead of "free".
            preview.Basis != PromotionBasis.Provisional && outcome.FreeShippingApplied, applied, currency,
            couponEvaluation.Status, enteredCode, couponEvaluation.Name, preview.Basis, renewals,
            block, blockedReason,
            storefrontCopy.Currency,
            CheckoutEndpoints.FlatShippingMinorFor(currency, config),
            unavailableProducts.Count > 0 || unpricedLines.Count > 0
                ? unavailableProducts.Select(u => new CartUnavailableLineResponse(u.Item.ProductId, u.Item.VariantId, u.Item.Title, u.Reason))
                    .Concat(unpricedLines.Select(i => new CartUnavailableLineResponse(i.ProductId, i.VariantId, i.Title, ProductUnavailableReason.NotPricedInCurrency)))
                    .ToList()
                : null));
    }

    /// <summary>
    /// Adds a line. Refused (problem+json, numeric <c>cartRefusal</c>) for an unknown product or variant, a currency the
    /// product has no price in, a cart in another currency — and, per ADR-0079, a product that is not for sale: Inactive
    /// (or its status unknown), deleted, or not published on the storefront the request names (gateway header, else the
    /// body's <see cref="AddItemRequest.StorefrontId"/> hint). With no store context only the status is checked; checkout
    /// re-checks every line against its admitted storefront.
    /// </summary>
    private static async Task<Results<Ok<CartResponse>, ProblemHttpResult>> AddItem(
        AddItemRequest request, HttpContext http, CartService carts, OrderingDbContext db, IConfiguration config, CancellationToken ct)
    {
        var product = await db.ProductCopies.Include(p => p.Variants).ThenInclude(v => v.Prices).SingleOrDefaultAsync(p => p.ProductId == request.ProductId, ct);
        if (product is null)
        {
            return OrderingProblems.CartRefused(CartRefusal.UnknownProduct, "Unknown product.");
        }

        var storefrontId = StorefrontContext.ChosenStorefrontId(http, request.StorefrontId, config);
        // ADR-0083: a store this request may not see (Private / InviteOnly, Preview or Password without its token) is
        // refused before anything else — 404 like an unknown store.
        if (storefrontId is { } named && await StorefrontContext.IsHiddenAsync(http, named, StorefrontContext.TenantOf(http), db, ct))
        {
            return OrderingProblems.CartRefused(CartRefusal.StorefrontUnavailable, "This storefront is not available.");
        }

        var status = await db.ProductStatusCopies.AsNoTracking().SingleOrDefaultAsync(s => s.ProductId == product.ProductId, ct);
        var publications = storefrontId is { } store
            ? await db.ProductPublicationCopies.AsNoTracking()
                .Where(p => p.ProductId == product.ProductId && p.StorefrontId == store).ToListAsync(ct)
            : [];
        var unavailable = ProductSellability.Check(status, storefrontId, publications);
        if (unavailable != ProductUnavailableReason.None)
        {
            return OrderingProblems.CartRefused(ProductSellability.CartRefusalFor(unavailable), ProductSellability.Message(product.Title, unavailable));
        }

        var selected = SelectVariant(product, request.VariantId);
        if (selected is null)
        {
            return OrderingProblems.CartRefused(CartRefusal.UnknownVariant, "Unknown variant.");
        }

        // Price in the storefront's currency (tenant-authored per-currency price); if the tenant set
        // no price for this currency the product is not sold there — reject rather than mis-price.
        var currency = string.IsNullOrWhiteSpace(request.Currency) ? selected.Currency : request.Currency!.Trim().ToUpperInvariant();
        var unitPrice = selected.PriceInCurrency(currency);
        if (unitPrice is null)
        {
            return OrderingProblems.CartRefused(CartRefusal.NotPricedInCurrency, $"This product is not available in {currency}.");
        }

        var key = EnsureCartKey(http);
        var cart = await carts.GetOrCreateAsync(UserId(http.User), key, ct);

        // A cart is single-currency: checkout prices, revalidates, and charges in one currency, so a
        // mixed cart would sum unlike units into a wrong total. Reject rather than mix.
        var cartCurrency = cart.Items.FirstOrDefault()?.Currency;
        if (cartCurrency is not null && !string.Equals(cartCurrency, currency, StringComparison.OrdinalIgnoreCase))
        {
            return OrderingProblems.CartRefused(CartRefusal.CurrencyConflict, $"Cart is in {cartCurrency}; empty it to shop in {currency}.");
        }

        var item = cart.Items.FirstOrDefault(i => i.ProductId == request.ProductId && i.VariantId == selected.VariantId);
        if (item is null)
        {
            var newItem = new CartItem
            {
                Id = Guid.CreateVersion7(),
                CartId = cart.Id,
                ProductId = product.ProductId,
                VariantId = selected.VariantId,
                VariantSku = selected.Sku,
                Slug = product.Slug,
                Title = product.Title,
                ImageUrl = product.ImageUrl,
                UnitPriceMinor = unitPrice.Value,
                Currency = currency,
                Quantity = request.Quantity,
            };
            cart.Items.Add(newItem);
            db.CartItems.Add(newItem);
        }
        else
        {
            item.Quantity += request.Quantity;
        }

        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(ToResponse(cart));
    }

    private static Task<Results<Ok<CartResponse>, ProblemHttpResult>> UpdateItem(
        Guid productId, UpdateItemRequest request, HttpContext http, CartService carts, OrderingDbContext db, CancellationToken ct) =>
        UpdateLine(productId, null, request, http, carts, db, ct);

    private static Task<Results<Ok<CartResponse>, ProblemHttpResult>> UpdateVariantItem(
        Guid productId, Guid variantId, UpdateItemRequest request, HttpContext http, CartService carts, OrderingDbContext db, CancellationToken ct) =>
        UpdateLine(productId, variantId, request, http, carts, db, ct);

    private static async Task<Results<Ok<CartResponse>, ProblemHttpResult>> UpdateLine(
        Guid productId, Guid? variantId, UpdateItemRequest request, HttpContext http, CartService carts, OrderingDbContext db, CancellationToken ct)
    {
        var cart = await carts.GetOrCreateAsync(UserId(http.User), EnsureCartKey(http), ct);
        var item = FindLine(cart, productId, variantId);
        if (item is null)
        {
            return OrderingProblems.CartRefused(CartRefusal.LineNotFound, "This item is not in the cart.");
        }

        if (request.Quantity <= 0)
        {
            cart.Items.Remove(item);
            db.CartItems.Remove(item);
        }
        else
        {
            item.Quantity = request.Quantity;
        }

        await db.SaveChangesAsync(ct);
        return TypedResults.Ok(ToResponse(cart));
    }

    private static Task<Ok<CartResponse>> RemoveItem(
        Guid productId, HttpContext http, CartService carts, OrderingDbContext db, CancellationToken ct) =>
        RemoveLine(productId, null, http, carts, db, ct);

    private static Task<Ok<CartResponse>> RemoveVariantItem(
        Guid productId, Guid variantId, HttpContext http, CartService carts, OrderingDbContext db, CancellationToken ct) =>
        RemoveLine(productId, variantId, http, carts, db, ct);

    private static async Task<Ok<CartResponse>> RemoveLine(
        Guid productId, Guid? variantId, HttpContext http, CartService carts, OrderingDbContext db, CancellationToken ct)
    {
        var cart = await carts.GetOrCreateAsync(UserId(http.User), EnsureCartKey(http), ct);
        var item = FindLine(cart, productId, variantId);
        if (item is not null)
        {
            cart.Items.Remove(item);
            db.CartItems.Remove(item);
            await db.SaveChangesAsync(ct);
        }

        return TypedResults.Ok(ToResponse(cart));
    }

    private static ProductVariantCopy? SelectVariant(ProductCopy product, Guid? variantId) =>
        variantId is { } id
            ? product.Variants.FirstOrDefault(v => v.VariantId == id)
            : product.Variants.OrderBy(v => v.PriceMinor).FirstOrDefault()
                ?? new ProductVariantCopy
                {
                    VariantId = Guid.Empty,
                    ProductId = product.ProductId,
                    Sku = "default",
                    PriceMinor = product.MinPriceMinor,
                    Currency = product.Currency,
                    StockQuantity = 0,
                };

    private static CartItem? FindLine(Cart cart, Guid productId, Guid? variantId) =>
        cart.Items.FirstOrDefault(i => i.ProductId == productId && (variantId == null || i.VariantId == variantId));

    private static CartResponse ToResponse(Cart cart)
    {
        var items = cart.Items
            .Select(i => new CartItemResponse(i.ProductId, i.VariantId, i.VariantSku, i.Slug, i.Title, i.ImageUrl, i.UnitPriceMinor, i.Currency, i.Quantity))
            .ToList();
        var subtotal = items.Sum(i => i.UnitPriceMinor * i.Quantity);
        var currency = items.FirstOrDefault()?.Currency ?? StoreCurrency;
        return new CartResponse(cart.Id, items, subtotal, currency);
    }
}

/// <summary>
/// <see cref="StorefrontId"/> (appended, optional) is a HINT naming the storefront the shopper is on, used only when the
/// gateway resolved no store (ADR-0072's precedence); it lets add-to-cart refuse a product not published there (ADR-0079).
/// </summary>
public record AddItemRequest(
    [property: Required] Guid ProductId, Guid? VariantId, [property: Range(1, 99)] int Quantity, string? Currency = null, Guid? StorefrontId = null);
public record UpdateItemRequest([property: Range(0, 99)] int Quantity);
public record CartItemResponse(Guid ProductId, Guid? VariantId, string? VariantSku, string Slug, string Title, string? ImageUrl, long UnitPriceMinor, string Currency, int Quantity);
public record CartResponse(Guid CartId, List<CartItemResponse> Items, long SubtotalMinor, string Currency);

/// <summary>One promotion the cart currently qualifies for, and what it takes off (ADR-0051).</summary>
public record AppliedPromotionResponse(Guid PromotionId, string Name, long DiscountMinor);

/// <summary>
/// The cart's money preview (ADR-0051). SubtotalMinor is the offer-resolved item value; the two discount
/// figures are reported separately because the storefront-wide discount is a store SETTING, not a
/// promotion; ItemsTotalMinor is what the goods cost after both, jointly capped at the subtotal.
/// </summary>
public record CartSummaryResponse(
    long SubtotalMinor, long StorefrontDiscountMinor, long PromotionDiscountMinor,
    long ItemsTotalMinor, bool FreeShippingApplied,
    List<AppliedPromotionResponse> AppliedPromotions, string Currency,
    // Coupon feedback (ADR-0052), appended with defaults. CouponStatus crosses HTTP as a NUMBER (platform
    // invariant); the storefront maps each member onto its own localized message, so the shopper is told
    // exactly which rule refused the code rather than a blanket "invalid coupon".
    CouponStatus CouponStatus = CouponStatus.None,
    string? CouponCode = null,
    string CouponPromotionName = "",
    // How settled the promotion decision is (ADR-0051). Settled = the same winner at every shipping
    // amount; Quoted = scored against the rate the shopper's address quoted (what checkout will charge);
    // Provisional = a shippable cart with no address yet, where a free-shipping promotion is in genuine
    // contention — the figures above are then the GUARANTEED FLOOR and free shipping "may apply".
    // Crosses HTTP as a NUMBER (platform invariant).
    PromotionBasis Basis = PromotionBasis.Settled,
    // What the cart's RECURRING lines cost per period from the next one on (ADR-0057), grouped by billing
    // period. Empty for a cart with no subscription. The figures deliberately exclude any discount that
    // does NOT ride renewals — an introductory promotion, and the storefront-wide percentage — so
    // "then x/month" is the price the shopper will actually be charged, not today's.
    List<CartRenewalResponse>? Renewals = null,
    // Why checkout would refuse this cart on this storefront (ADR-0059) — None when it would not. Crosses
    // HTTP as a NUMBER (platform invariant). CurrencyMismatch: the cart is in another currency than the
    // store sells in; the figures above are then the UNPRICED add-time subtotal (no promotion, discount or
    // renewal is evaluated for a cart checkout will not take). SupplyUnavailable: a line's only covering
    // offers here are from unapproved suppliers. CheckoutBlockedReason is checkout's own 400 text.
    CheckoutBlock CheckoutBlock = CheckoutBlock.None,
    string? CheckoutBlockedReason = null,
    // The currency this storefront sells in (null when no storefront config is projected).
    string? StorefrontCurrency = null,
    // What checkout charges for shipping when the shopper selects no carrier rate (ADR-0071): the cart currency's flat
    // fallback in ITS minor units, or null when that currency has none (checkout then requires a quoted rate).
    long? FlatShippingMinor = null,
    // The lines checkout would refuse (ADR-0079): an unsellable product — Inactive, deleted, not published on this
    // store, or its variant gone — or no price in the cart's currency (audit F9). Reason crosses HTTP as a NUMBER
    // (ProductUnavailableReason). Null when every line can be sold.
    List<CartUnavailableLineResponse>? UnavailableLines = null);

/// <summary>One cart line checkout would refuse, and why (<see cref="ProductUnavailableReason"/>, ADR-0079).</summary>
public record CartUnavailableLineResponse(Guid ProductId, Guid? VariantId, string Title, ProductUnavailableReason Reason);

/// <summary>
/// What the cart's recurring lines of one billing period cost per period after the first. <see cref="TaxAdded"/>
/// (appended, default false): the storefront is tax-EXCLUSIVE with a non-zero rate, so each renewal is charged
/// <see cref="AmountMinor"/> PLUS the storefront's rate in force at the renewal (owner decision 2026-10-15) — the
/// storefront renders "+ tax". False on inclusive / 0% stores (the amount is the charge) and when every line of the
/// group is destination-exempt for the known ship-to.
/// </summary>
public record CartRenewalResponse(BillingPeriod BillingPeriod, long AmountMinor, bool TaxAdded = false);
