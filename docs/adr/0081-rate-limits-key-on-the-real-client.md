# 0081 — Rate limits key on the real client: signed client IP, trusted proxies only, per-account windows

Status: Accepted — implemented
Area: Gateway / Storefront / Admin / Supplier Portal / security
Decided: audit 2026-12-03 remediation, work package B1 (security F-H High, F-F)
Touches: [0011](./0011-yarp-gateway-single-origin.md) (the gateway is the single origin and does the rate limiting), [0044](./0044-self-hosted-redis-cache-ratelimit-idempotency.md) (the Redis limiter, its partition and outage toggle), [0019](./0019-blazor-server-admin.md) (the Admin forwards the gateway session), [0026](./0026-service-accounts-and-cli.md) (the CLI calls the gateway directly)

## Context

The gateway partitioned its rate limit by `tenant + storefront + Connection.RemoteIpAddress`, with no forwarded-header
handling (ADR-0044). Login, register and password reset are Next.js **server actions**, and every other storefront
page and action also calls the gateway from the storefront server. So **every shopper shared the storefront server's
address**: one auth window of 30/min for the whole store, which anyone could exhaust to lock everyone out of login,
register and reset (F-H), and one 1000/min window for all browsing and checkout. The Admin and Supplier Portal sign-in
endpoints call the gateway the same way, so one operator could lock out all others. Behind any load balancer or
ingress, every browser would have shared the proxy's address (F-F). The tight window also covered only `/login`,
`/register` and `/password-reset`: `/mfa/step-up` had no throttle at all, `/mfa/challenge` only account lockout, and
`/verify-email` and `/convert-guest` fell into the 1000/min window. Nothing limited one account being tried from many
addresses.

Next.js (15.5) complicates "forward the client IP": its server sets `X-Forwarded-For` to the socket peer only when the
request has none (`req.headers['x-forwarded-for'] ??= socket.remoteAddress`). A browser-supplied header is kept as is,
and the socket address is then lost.

## Decision

1. **Server-side callers send the client's address as an HMAC-signed pair.**
   - Headers: `X-3C-Client-Ip: <ip>` and `X-3C-Client-Ip-Signature: <unix seconds>.<base64url(HMAC-SHA256(key,
     "<unix seconds>.<ip header text>"))>`. The MAC covers the header text exactly as sent, so the TypeScript signer
     needn't reproduce .NET's IPv6 formatting.
   - The gateway (`ClientIpMiddleware`, right after the trusted-proxy step) **always strips both headers**. Only when
     the signature verifies under its key, constant-time, and is at most 120 s old (30 s future skew allowed) does the
     signed address replace `Connection.RemoteIpAddress`. YARP then forwards that address to the services as their
     `X-Forwarded-For`.
   - Signers: the storefront (`lib/client-ip.ts`, applied to EVERY server-side gateway call through `clientIpHeaders()`
     in `lib/gateway.ts`), and the Admin and Supplier Portal `/auth/login` (the gateway login and MFA-challenge calls,
     `ClientIpSigner`). Both implementations are pinned to one test vector.
   - Key: `ClientIp:SigningKey` on the .NET hosts, and `CLIENT_IP_SIGNING_KEY` on the storefront, one shared value. In
     Development the .NET hosts default to a committed DEV-ONLY key (`TrustedClientIp.DevSigningKey`). The bare-run and
     compose storefront get the same key from `scripts/lib/client-ip.sh`, and the dev Helm install from
     `clientIp.devSigningKey` (a gateway test pins all three equal). **Outside Development the dev key, or any key
     shorter than 32 characters, counts as no key**, so a published secret never makes a header trustworthy.
     `launch.sh --env prod` generates a key, Helm reads `ClientIp__SigningKey` from the deploy Secret
     (`make-secret.sh`), and `rotate-secrets.sh` prints one.
   - A host without a key still starts, with a warning: the gateway then keys server-side callers on their own address
     (degraded, never spoofable).
2. **`X-Forwarded-For` counts only from configured proxies.** `ForwardedHeaders:KnownProxies` /
   `ForwardedHeaders:KnownNetworks` / `ForwardLimit` (default 1, the rightmost entry), shared by the gateway, Admin and
   Supplier Portal (`TrustedForwardedHeaders`). ASP.NET's loopback defaults are cleared. ASP.NET's
   ForwardedHeadersMiddleware **trusts every peer when both lists are empty**, so with nothing configured the
   middleware is **not added at all**. Bare-run and compose configure nothing: a browser's own `X-Forwarded-For` to the
   gateway is ignored. Helm sets `forwardedHeaders.knownNetworks` (RFC 1918 by default; the gateway Service is
   ClusterIP, reachable from outside only through the ingress, which appends the real peer).
3. **The storefront resolves the shopper from its own `X-Forwarded-For`, counting trusted hops from the right.** The
   value is the entry `TRUSTED_PROXY_HOPS` from the right (Helm `clientIp.storefrontTrustedProxyHops`, compose
   `STOREFRONT_TRUSTED_PROXY_HOPS`, default 0). Entries are normalised (port, brackets, `::ffff:`) and must parse as an
   IP. **Known limitation:** with 0 hops (dev, or a storefront exposed directly) a client that sends its own
   `X-Forwarded-For` is believed, because Next.js then drops the socket address. That client chooses only its own
   per-IP key: the per-account window (4) still bounds attacks on one account, and it can't lock other shoppers out.
   Production puts a proxy in front of the storefront and sets the hop count.
4. **Every unauthenticated identity mutation gets the tight window, plus a per-account window.**
   - Routes (`RateLimitPolicy.ClassifyAuthRoute`): login, register, convert-guest, verify-email, password-reset/*,
     mfa/challenge, mfa/step-up. They are matched by path segment, case-insensitive, with empty segments ignored, so
     `//api//identity//LOGIN` can't dodge them.
   - Client window: `auth:<tenant>:<storefront>:<ip>`, `AuthPermitLimit` (30/min). IPv6 is keyed by its /64.
   - Account window: `acct:<tenant>:<hash>`, `AccountPermitLimit` (10/min), tenant-wide across storefronts and
     addresses (email is unique per tenant). The hash is a truncated SHA-256 of the trimmed, lower-cased `email`.
     For login, register, convert-guest and password-reset/request it is read from the JSON body: a bounded read (16
     KB) that rewinds the body for the proxy, with the **last** case-insensitive `email` key winning, the same key
     Identity's binder uses. For the MFA steps it is the `3c_session` cookie. Emails and tokens never appear in Redis
     keys or logs.
   - A request must pass every window; each one consumes a permit. The Redis/in-process backends and the outage
     toggle are unchanged (ADR-0044); the in-process limiter derives the `acct:` limit from the key prefix.
   - Dev/E2E raise `AccountPermitLimit` alongside the other limits (`run-all.sh`), because the suites sign the same
     seeded accounts in many times a minute.

## Rejected

- **The storefront sets `X-Forwarded-For` and the gateway trusts the storefront's network.** In bare-run the browser and
  the storefront are both loopback, and in compose port-published traffic arrives from the bridge gateway, inside the
  compose subnet. Trusting either would let a browser talking to the gateway directly choose its own key. A signature
  doesn't depend on topology.
- **Per-account limiting inside Identity.** The window and outage policy belong to the gateway (ADR-0011/0044). Identity
  keeps its own account lockout as a second, independent control.
- **A shorter-lived or request-bound signature (method/path in the MAC).** The pair only travels server to gateway
  inside the deployment and is stripped before any service sees it. A replay within 120 s gains only the same
  shopper's window.

## Consequences

- One shopper, or one operator, can no longer lock out everyone else's login, register or reset. The storefront's
  browsing and checkout calls are likewise per shopper (the 1000/min window).
- Dev, compose and Helm all work without per-deployment setup. Production needs one more secret (a deploy without it
  logs `Signed client IPs are not trusted` and falls back to the old shared behaviour).
- The gateway reads the bodies of the email-keyed identity routes (bounded, and buffered so they can be rewound).
- Pinned by: `ClientIpSignatureTests`, `RateLimitPolicyTests`, `GatewayAuthRateLimitTests` (the whole pipeline: 31
  bad logins from shopper A don't block shopper B; a spoofed `X-Forwarded-For` or a forged signature buys no new
  window; one account from 11 addresses is refused) and `TrustedForwardedHeadersTests` (src/Gateway/tests, e2e-verify
  A3zz8); `e2e/client-ip-forwarding.spec.ts` (TS vector + resolution, A7e; live: a storefront login reaches the gateway
  as the browser, `source=signed`, L20).
