# 0083 — Storefront visibility is enforced: private stores are hidden, password stores need a signed access token, Preview needs an operator's link

Status: Accepted — implemented
Area: Catalog / Ordering / Storefront / Admin / Gateway / security
Decided: audit 2026-12-03 remediation, work package B4 (security F-M, plan decision default D5)
Touches: [0023](./0023-strict-multi-tenancy.md) (storefronts are public / private / password / invite), [0043](./0043-storefront-scoped-carriers-payments-and-go-live-gate.md) (go-live gate), [0072](./0072-checkout-storefront-is-gateway-resolved-and-admitted.md) (item 6: visibility extends `StorefrontRefusal`), [0079](./0079-product-sellability-reaches-ordering.md) (republish-facts), [0081](./0081-rate-limits-key-on-the-real-client.md) (auth window), [0082](./0082-browser-security-headers-and-secure-cookies.md) (cookie flags)

## Context

A storefront has a `Visibility` (Public / Password / InviteOnly / Private) and an `AccessPasswordHash`, but only a
setter and a column existed: nothing read them. The anonymous `GET /storefronts/public` returned any Active **or
Preview** store by host, slug or currency, a storefront-scoped search or product page answered for any store id, and
checkout admitted any live store (ADR-0072). So Private, Password and InviteOnly stores were fully public, and Preview
stores were public too. The Admin never even sent a password (the API took a client-supplied "hash"), so a Password store
could not be saved from the UI. The PRD has no visibility section; the rule is plan default D5.

There is no invite or allow-list model (tenant memberships are tenant-wide, not per storefront).

## Decision

1. **One rule** (`StorefrontAccessPolicy` in Catalog, `CheckoutGate.AccessRefusal` in Ordering — the same table,
   duplicated because services share no domain code):

   | Store | Without a token | With a password token (current password) | With a preview token |
   |---|---|---|---|
   | Draft / Paused / Archived | hidden | hidden | hidden |
   | Preview (any visibility) | hidden | hidden | open |
   | Active + Public | open | open | open |
   | Active + Password | password page | open | open |
   | Active + Private / InviteOnly | hidden | hidden | open |

   **InviteOnly behaves as Private** — there is no invite model to check. "Hidden" is answered exactly like an unknown
   store, so an id or slug never reveals that a hidden store exists: Catalog 404, Ordering 400 `UnknownStorefront` (21,
   ADR-0072's answer for unknown / foreign stores — a distinct 404 would leak existence). Only an Active, Public store
   is **indexable**.

2. **The proof is a self-authenticating HMAC token**, not a trusted header:
   `sfa1.<storefront id, 32 hex>.<p|v>.<expiry unix s>.<version>.<base64url HMAC-SHA256(key, all before the last dot)>`
   (`BuildingBlocks.Infrastructure/StorefrontAccess/StorefrontAccessToken`). Kind `p` = the shopper entered the
   password; its `version` is the first 16 hex of SHA-256 over the stored password hash, so **a new password revokes
   every older token** (the hash is salted afresh). Kind `v` = an operator's preview link. Key
   `StorefrontAccess:SigningKey`, shared by Catalog (mints + verifies) and Ordering (verifies); a committed dev key in
   Development only, ignored elsewhere; no key = no token minted or accepted — non-public stores stay closed (fail
   closed, warning at startup). Prod: `launch.sh --env prod`, `rotate-secrets.sh`, Helm `make-secret.sh` (optional
   secret key for catalog + ordering).

3. **Forwarding.** The storefront keeps each token in an HttpOnly cookie **per store** (`3c_sfa_<id>`, ADR-0082
   `privateCookie()` — Secure outside local dev — expiring with the token) and forwards every one it holds (≤ 8) as
   `X-3C-Storefront-Access` on each server-side gateway call (`gatewayFetch`, the cart / checkout actions). The gateway
   passes it through; the service verifies it. **Deviation from the plan's suggestion** ("storefront server verifies the
   cookie, gateway passes a trusted claim"): the token is already unforgeable, so a second channel would add a key and
   a header to strip without adding trust; and only Catalog knows the current password version, which Ordering learns
   from the config event. A token a browser obtains is equivalent to knowing the password, by design.

4. **Catalog surfaces.**
   - `GET /storefronts/public`: open → 200 (+ `indexable`); password → **403** problem+json with `storefrontId`, `name`,
     `storefrontAccess` 2 (what the password page needs); hidden → 404. The currency fallback lands only on an open store.
   - `GET /products?storefrontId=` and `GET /products/{slug}?storefrontId=` → 404 for a store the caller may not see.
   - `POST /storefronts/{id}/access` `{ password }` (anon): an Active Password store's password → 200
     `{ storefrontId, token, expiresAt }` (24 h, `StorefrontAccess:PasswordTokenHours`); 401 wrong; 404 for any other
     store; 503 without a key. Argon2id (Konscious, Identity's parameters, duplicated). **Rate-limited by the gateway's
     tight auth window** (`AuthRoute.StorefrontUnlock`, per client, ADR-0081); no per-store window, since that would let
     anyone lock every shopper out of a busy store.
   - `POST /admin/storefronts/{id}/preview-link` (admin, audited `catalog.storefront.preview_link`): an Active or
     Preview store → `{ token, expiresAt, path }`, `path` = `/preview/storefront?token=…&to=/<slug>` (24 h,
     `PreviewTokenHours`); 400 for other states.
   - Create / update take the operator's **plaintext** `accessPassword` (8–200 chars, over TLS) and hash it; null keeps
     the current password; leaving Password visibility drops it. The client-supplied `accessPasswordHash` field is gone
     (ignored if sent). Responses carry `hasAccessPassword`, never the hash.

5. **Ordering.** `StorefrontConfigChanged` gains `Visibility` (int?, Catalog's numbers), `IsPreview`, `AccessVersion`
   and `AsOf` (additive). `StorefrontTaxCopy` stores them; a message without `Visibility` (an older publisher) projects
   **Private**, and the migration makes existing rows Private — fail closed — until `POST
   /admin/products/republish-facts`, which now also re-sends every storefront config of the tenant (dev `--seed` already
   calls it). An older `AsOf` never overwrites a newer copy. `CheckoutGate.StorefrontRefusal(copy, tenant, preview,
   password)` checks: unknown/foreign → 21; hidden → 21; Password without a token → **403 `StorefrontAccessRequired`
   31**; then live (11). Checkout, `/cart/summary` and `/cart/shipping-quotes` share it; `POST /cart/items` on a hidden
   or locked store → **404 `cartRefusal` 9 `StorefrontUnavailable`**.

6. **Storefront app.** `resolveStorefrontGate()` (cookie slug → host → env): a password store renders
   `StorefrontPasswordGate` in place of every page (root layout) and on `/<slug>`; a hidden or unknown slug is
   `notFound()` (unknown slugs used to render a placeholder landing). `app/preview/storefront` stores a preview token
   and redirects (relative `Location`, same-site path only). Pages of a non-indexable store carry `robots: noindex,
   nofollow`; `robots.txt` disallows everything and the sitemap is empty for them.

7. **Admin.** A password field appears for Password visibility (blank on edit = keep), a hint explains every mode, and
   Active / Preview rows get a **Preview link** button.

8. **Demo data.** Path-slug demo stores were left in Preview ("activate needs a canonical domain") and every E2E flow
   shopped them. Now each gets its own demo host (`<slug>.demo.3commerce.localhost`, never used to reach it), a carrier,
   and is activated once its payment readiness has reached Catalog (`activate_demo_storefront`, retried).

## Consequences

- Hidden stores are hidden on every anonymous surface Catalog and Ordering own; checkout of a Preview store needs the
  operator's link (as testing a preview store requires).
- Search without `storefrontId` still lists the tenant's active catalogue (products are tenant-owned, not store-owned);
  a hidden store's own prices, discount, theme and offers are never shown.
- A host mapped to a private store answers like an unmapped host (generic catalogue, indexable robots) — by design,
  revealing it would leak the store.
- Upgrading a DB: Ordering copies are Private until republish-facts; demo stores need one `--dummy-data` run to go live.

## Alternatives rejected

- **Gateway-verified token → trusted `X-3C-*` header**: another key and header to strip; the gateway can't know the
  current password version.
- **Treat a missing `Visibility` as Public**: an older publisher would reopen a private store.
- **Per-store unlock rate limit**: a denial-of-service lever against legitimate shoppers.
- **Making Preview public in Development**: dev and prod would differ on a security rule; the seed activates instead.

Pinned by `StorefrontVisibilityTests` (Catalog unit), `CheckoutGateTests` + `StorefrontVisibilityProjectionTests`
(Ordering unit), `RateLimitPolicyTests` / `GatewayAuthRateLimitTests`, `StorefrontVisibilityCatalogTests` +
`StorefrontVisibilityCheckoutTests` (integration), and `e2e/storefront-visibility.spec.ts` (Playwright).
