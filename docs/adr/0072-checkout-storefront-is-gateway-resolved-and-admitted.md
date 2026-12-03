# 0072 — Checkout's storefront comes from the gateway and must be a live store of the tenant

Status: Accepted — implemented
Area: Checkout / tenancy / money
Decided: audit 2026-12-03 remediation, work package A2 (audit money F17, security F-N)
Touches: [0023](./0023-strict-multi-tenancy.md) (browsers and the CLI never supply tenant or storefront context), [0038](./0038-per-currency-shelf-prices-and-tax-entry.md) / [0055](./0055-discounted-refund-basis-and-storefront-scoped-tax.md) (tax by storefront), [0059](./0059-checkout-enforces-storefront-currency-and-catalog-offer-gate.md) (checkout refusal codes), [0071](./0071-shipping-charged-from-a-recorded-quote.md)

## Context

`POST /checkout` picked its storefront as `request.StorefrontId ?? X-3C-Storefront-Id ?? tenantId`, so the body won.
It then looked up the `StorefrontTaxCopy` by id alone, without the tenant. `GET /cart/summary?storefrontId=` did the
same. Every storefront rule keys off that id: offer prices, promotions, the storefront-wide discount, the ship-to
allowlist, the live check and the tax rate.

- **An unknown id** gave a null copy. The null copy skipped the currency gate, the ship-to allowlist and the live check,
  and `StorefrontRateTaxStrategy.For(null)` charged 0 % tax. A US shopper skipped sales tax; an inclusive store
  recorded no GST/VAT, so the merchant under-remitted. Payments then fell back to the host's default account.
- **A known private or B2B store's id** bought at that store's offer prices and discount, under its ship-to rules,
  from any other store of the tenant.
- **Another tenant's store id** was found too, because the lookup had no tenant filter.

ADR-0023 already says browsers and the CLI never supply storefront context. The body field exists only because the
gateway cannot tell path-based demo stores apart: for any host without a mapped store (all of local dev, and every
`/{slug}` store) its `DomainResolutionMiddleware` stamps the synthetic `Tenancy:DefaultStorefrontId`.

## Decision

1. **One admission rule, shared by checkout and the cart preview.** `StorefrontContext.ResolveAsync` (Ordering API)
   picks the storefront and admits it. `POST /checkout` and `GET /cart/summary` both call it, so the preview never
   prices a store that checkout would refuse. The pure parts live in `CheckoutGate` (`ChooseStorefrontId`,
   `StorefrontRefusal`).
2. **The gateway header wins.** A real `X-3C-Storefront-Id` (anything except the synthetic default) decides. The
   client's id (checkout body `storefrontId`, summary query `storefrontId`) is a hint. It is used only when the gateway
   resolved no store, that is when the header is missing or is the synthetic default. A hint that disagrees with a real
   header is ignored, not refused, so a stale storefront cookie cannot break a checkout on a mapped domain. The preview
   and the charge then still agree, because both ignore it.
3. **The store must be real, the tenant's, and live.** Whichever id was picked must have a `StorefrontTaxCopy` whose
   `TenantId` equals the gateway's `X-3C-Tenant-Id` and whose currency is set. Otherwise the result is the new
   `CheckoutBlock.UnknownStorefront = 21` (400 problem+json). Unknown and foreign stores get the same answer, so an id
   never reveals whether it exists elsewhere. A copy that is not live is `StorefrontNotOpen = 11`, now checked before
   anything is priced. With no store context at all the result stays `StorefrontRequired = 4`.
4. **No null-copy shortcuts.** `CheckoutGate.MismatchedCurrency`, `StorefrontRateTaxStrategy.For` and
   `TaxStrategySelector.For` / `NeedsDistanceSalesTurnover` now take a non-null copy. The "no projected copy = not
   gated, 0 % tax" fallback is gone, and so is the `?? tenantId` storefront.
5. **The cart preview refuses the same way.** `GET /cart/summary` with a non-empty cart answers 400 problem+json with
   `checkoutBlock` 4 / 21 / 11, the same codes checkout uses. The storefront app already treats a non-OK summary as "no
   summary" and falls back to its own plain cart arithmetic. An empty cart still answers 200 with zeros.
6. **Visibility extends this rule (audit B4).** Private, Password, InviteOnly and Preview-by-token enforcement belongs
   in `CheckoutGate.StorefrontRefusal` / `StorefrontContext`, once Ordering's copy carries the storefront's visibility
   (an additive `StorefrontConfigChanged` field). Nothing else may decide storefront admission.

## Consequences

- Seeds, live flows and Playwright helpers keep working. They check out through the gateway with the body id of a
  published (live) demo store of the default tenant, and the gateway stamps its synthetic default.
- The in-process integration hosts have no gateway. `Phase3Fixture` seeds a real, live default store (tenant
  `…0001`, EUR, 0 %), and a startup filter on the Ordering host stamps it as the gateway would for a request with no
  store header. Suites that sell in another currency name their own seeded store.
- A storefront whose `StorefrontConfigChanged` has not reached Ordering yet cannot take orders, because checkout
  refuses it instead of selling it untaxed. This is the same lag the currency and live gates already had.
- Pinned by `CheckoutGateTests` (choice + admission, unit), `OrderingProblemsTests` (wire value 21) and
  `StorefrontTrustTests` (integration: unknown, foreign, not live, header versus body, the hint behind the synthetic
  default, and inclusive and exclusive totals unchanged).
