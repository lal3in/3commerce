# 0082 — Browser security headers and Secure cookies: one policy per surface, nonce CSP on the storefront

Status: Accepted — implemented
Area: Storefront / Admin / Supplier Portal / Gateway / Identity / Ordering / security
Decided: audit 2026-12-03 remediation, work package B3 (security F-G Medium)
Touches: [0011](./0011-yarp-gateway-single-origin.md) (the gateway is the public API origin), [0019](./0019-blazor-server-admin.md) (Blazor Server admin), [0066](./0066-storefront-browser-and-ssr-telemetry.md) (Faro RUM through the same-origin `/rum` relay), [0067](./0067-glitchtip-error-inbox.md) (GlitchTip is fed server-side), [0081](./0081-rate-limits-key-on-the-real-client.md) (forwarded headers are trusted only from named proxies)

## Context

The audit found (F-G):

- **The session cookie the browser holds had no `Secure` flag.** Login is a server action: the storefront reads
  Identity's `Set-Cookie` and re-sets `3c_session` itself with `{httpOnly, sameSite: lax, path}` only. Identity's own
  cookie used `Secure = Request.IsHttps`, and Ordering's cart cookie the same. TLS is terminated upstream (ingress /
  load balancer), so both hops see plain http in production and the flag was never set. The cart, guest-detail,
  locale and storefront-pin cookies had no `Secure` either. Only the ship-to cookie had it (`NODE_ENV==='production'`).
  The Admin and Supplier Portal use ASP.NET's defaults: the sign-in ticket follows the request (`SameAsRequest`, so
  false behind TLS termination), and the antiforgery and culture cookies never set it.
- **No surface sent any browser security header**: no HSTS, CSP, `X-Frame-Options`/`frame-ancestors`, `nosniff`,
  `Referrer-Policy` or `Permissions-Policy`, on the storefront, the Admin, the Supplier Portal or the gateway.

## Decision

### 1. Cookies are Secure everywhere but local development

- **Storefront**: every cookie it sets goes through `lib/cookie-options.ts`. `privateCookie()` (HttpOnly) covers
  `3c_session`, `3c_cart`, `3c_guest_email`, `3c_guest_details` and `3c_shipto`; `preferenceCookie()` (script-readable,
  no authority) covers `3c_locale` and `3c_storefront`. All are SameSite=Lax, path `/`, and `Secure` in a production
  build (`NODE_ENV=production`: `next start` / the standalone server), off under `next dev`. `COOKIE_SECURE=true|false`
  overrides the default either way. Use it only for a deliberately plain-http deployment on a non-local host, never as
  the production setting.
- **.NET hosts** (Identity, Ordering, Admin, Supplier Portal): `CookieSecurity` in `BuildingBlocks.Observability/WebSecurity`
  configures ASP.NET's `CookiePolicyOptions`. `Secure` is `Always` outside Development and `SameAsRequest` in
  Development, and `MinimumSameSitePolicy` is Lax. `Cookies:Secure` (bool) overrides it, as above. The cookie policy
  wraps `Response.Cookies`, so every Append is upgraded and never downgraded: endpoint cookies, cookie-auth tickets,
  antiforgery and culture. The endpoints no longer set `Secure = IsHttps`.
- Browsers (Chromium, Firefox) and curl accept and send a Secure cookie on `http://localhost`. So the production-mode
  e2e run (`e2e-verify.sh --live`, CI `browser-e2e`: standalone storefront over http://localhost) exercises the real
  flag, and the curl-driven live checks keep working.
- Rejected:
  - **deciding from `X-Forwarded-Proto`**: the gateway trusts forwarded headers only from named proxies (ADR-0081), and
    a missing header would silently drop the flag;
  - **`__Host-` cookie names**: they would rename the session and cart cookies across every service, the gateway's
    session middleware and the CLI. That is a migration of its own, for little extra over Secure + path `/`.

### 2. Browser security headers, one policy per surface

| Header | Storefront | Admin / Supplier Portal | Gateway (API) |
|---|---|---|---|
| `X-Content-Type-Options` | `nosniff` | `nosniff` | `nosniff` |
| `Referrer-Policy` | `strict-origin-when-cross-origin` | same | same |
| `X-Frame-Options` | `DENY` | `DENY` | `DENY` |
| `Permissions-Policy` | `camera=(), microphone=(), geolocation=(), usb=(), payment=(self "https://js.stripe.com")` | same, `payment=()` | same, `payment=()` |
| `Strict-Transport-Security` | `max-age=31536000; includeSubDomains`, production build AND request over https | same value, outside Development AND over https | same |
| `Content-Security-Policy` | per-request **nonce** policy (below) | Blazor policy (below) | `default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'` |

**HSTS.** It is sent only when the request reached our edge over https: the first `X-Forwarded-Proto` hop, else the
connection's own scheme. A browser ignores HSTS over http anyway, and a cached policy for `localhost` would break every
other local port, so dev never sends it. A spoofed `X-Forwarded-Proto` only changes the requester's own response.
**No `preload`**: it is close to irreversible, so the owner must opt in.

**Storefront CSP** (`lib/security-headers.ts` `buildCsp`, sent by `middleware.ts` on every page; the static headers come
from `next.config.ts` `headers()` on every response, API routes and static files included):

```
default-src 'self';
script-src 'self' 'nonce-<per request>' 'strict-dynamic' https://js.stripe.com https://*.js.stripe.com [next dev: 'unsafe-eval'];
style-src 'self' 'unsafe-inline';
img-src 'self' data: blob: https:;
font-src 'self' data:;
connect-src 'self' https://api.stripe.com [PUBLIC_GATEWAY_URL origins] [next dev: ws: wss:];
frame-src https://js.stripe.com https://*.js.stripe.com https://hooks.stripe.com;
worker-src 'self' blob:; manifest-src 'self'; object-src 'none'; base-uri 'self'; form-action 'self';
frame-ancestors 'none'; [over https: upgrade-insecure-requests]
```

- **Nonce, not an allowlist.** Middleware generates a nonce per request and puts the same header on the request and the
  response. Next.js (App Router) reads the nonce back from the request header and stamps it on its bootstrap, chunk and
  flight scripts. `'strict-dynamic'` then trusts the chunks those load, so scripts never need `'unsafe-inline'` or a
  host list. The `'self'` and https hosts only matter to CSP2-era browsers. Every page is already dynamic (the root
  layout reads cookies), so per-request nonces cost no static optimisation.
- **JSON-LD** `<script type="application/ld+json">` blocks are data, which CSP does not govern. Their escaping is
  audit F-K's job.
- **Styles keep `'unsafe-inline'`**: React `style=` attributes, the per-storefront theme `<style>` (sanitised tokens,
  mt5_6) and Stripe's injected styles.
- **Stripe Payment Element** (SAQ-A): Stripe's documented allowances for script, frames (3-D Secure through
  `hooks.stripe.com`) and its API. The storefront has no Stripe.js yet (payment is confirmed server-side, or by the
  mock provider), so these are forward-looking, kept so that wiring in the Payment Element needn't rediscover them.
  The observability spec's Stripe stand-in iframe and fetch already rely on them.
- **Faro RUM** posts to the same-origin `/rum` (ADR-0066) and **GlitchTip** is fed server-side by that relay
  (ADR-0067), so neither needs a host.
- **Product imagery** comes from any https host (catalog importers), so `img-src https:`.
- **Framing.** Nothing legitimately frames the storefront: admin preview opens a tab, and Stripe frames are children,
  not ancestors. So `frame-ancestors 'none'` + `X-Frame-Options: DENY`. The observability spec that checks Faro never
  starts inside a frame now serves its framed copy without those two headers, to keep exercising Faro's own guard.
- **Residual**: middleware's matcher skips paths with a dot. A product slug containing `.` renders without a CSP: the
  other headers still apply, and there is no nonce mismatch, since none is enforced.

**Blazor CSP** (Admin, Supplier Portal; `SecurityHeaders.ContentSecurityPolicy(BlazorServer)`):

```
default-src 'self'; script-src 'self' 'unsafe-hashes' 'sha256-<image fallback onerror>';
style-src 'self' 'unsafe-inline'; img-src 'self' data: https:; font-src 'self' data:;
connect-src 'self' ws(s)://<own host>; object-src 'none'; base-uri 'self'; form-action 'self'; frame-ancestors 'none'
```

- Blazor Server (.NET 9+) writes its own `Content-Security-Policy: frame-ancestors 'self'` on interactive pages. It
  is switched off (`AddInteractiveServerRenderMode(o => o.ContentSecurityFrameAncestorsPolicy = null)`): with it on,
  the header was already present and our full policy never reached those pages. The admin spec asserts the full
  policy on each interactive page.
- Blazor Server needs neither eval nor inline script. The SignalR circuit's websocket goes back to the page's own host
  (named explicitly, because `'self'` misses ws/wss in older engines).
- The Admin's plain-HTML image fallback (`onerror="this.onerror=null;this.src='/img/image-placeholder.svg'"`,
  fe_audit_4) runs **by hash** (`'unsafe-hashes'`), so no other inline handler can run. `SecurityHeadersTests` recomputes
  the hash from every inline handler in the `.razor` files, so editing the attribute without the hash fails the unit
  lane.
- The middleware runs first and writes in `OnStarting` with `TryAdd`, so short-circuits (health, 404, 429) carry the
  headers, and a header an endpoint set itself wins — except `X-Frame-Options`, always `DENY` (ASP.NET antiforgery writes `SAMEORIGIN` with every token, which would contradict `frame-ancestors 'none'`).

### 3. Changing the policy

A new third-party browser dependency changes three things in the same PR:

- its origin goes into the matching directive in `lib/security-headers.ts` (storefront) or `SecurityHeaders.cs` (.NET);
- this ADR's tables are updated;
- `security-headers.spec.ts` (storefront + admin) is kept green.

The spec fails on any `securitypolicyviolation` event or CSP console error across the key journeys: home, product,
cart, guest checkout with the payment step and mock payment, register, login and account on the storefront; sign-in,
catalog, orders, ledger and Mission Control on the admin. A piece that genuinely cannot be made to work under the
enforced policy goes into a `Content-Security-Policy-Report-Only` directive, documented here, never a blanket
`'unsafe-inline'` script.

## Consequences

- A plain-http deployment on a non-local host can't sign in (the browser drops Secure cookies) until it sets
  `COOKIE_SECURE=false` / `Cookies:Secure=false`, or, better, gets TLS. Local bare-run (Development, `next dev`) and the
  localhost e2e runs are unaffected.
- No new endpoints, contracts or data. No backfill: cookies set before the change regain the flag on their next
  re-issue (login, cart creation).
- Pinned by:
  - `SecurityHeadersTests` (Gateway tests, unit lane A3zz9): headers, the HSTS rule, the Blazor CSP, the onerror hash,
    the cookie policy matrix, and a production host behind TLS termination;
  - `IdentityAuthTests.Login_cookie_takes_its_Secure_flag_from_the_host_policy_not_the_hop` (integration);
  - `e2e/security-headers.spec.ts` + `e2e-admin/security-headers.spec.ts` (L20, browser-e2e).
