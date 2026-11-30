# 7. Tools/Features

Detailed feature specifications, grouped by owning service.

## Identity service

| Feature | Specification |
|---|---|
| Registration | Email + password (Argon2id via vetted library; per-user salt; tuned memory/iterations). Email verification token (single-use, expiring) sent via Notifications worker. |
| Login / sessions | Opaque 256-bit random session token, stored server-side (session table: user, created, expires, revoked). Cookie: `Secure; HttpOnly; SameSite=Lax`. Logout = revoke row. Sliding expiry. |
| Session introspection | Endpoint for the gateway; gateway caches positive results ≤ 60 s, so revocation takes effect within a minute. |
| Password reset | Single-use expiring token by email; on reset, revoke all sessions. |
| Guest conversion | Order-confirmation email link sets password → account created → guest orders (matched by verified email) attached. |
| Roles | `customer` default; operator access via tenant-scoped, admin-defined RBAC roles over the code-defined `PermissionRegistry`, decided by the Identity PDP and enforced by each service's PEP (ADR-0025). Claims carry tenant + principal; principals span tenants (ADR-0023). *(Post-MVP; the MVP had `customer`/`admin` only.)* |
| MFA, tenants, service accounts | *(Delivered post-MVP)* TOTP enrollment/challenge/step-up + tenant MFA policy (def_1/mt6_10); tenants/principals (ADR-0023); service accounts for the CLI (ADR-0026). |
| Account lockout | Progressive delay after repeated failures per account + per IP (rate-limited additionally at gateway). |

## Catalog service

| Feature | Specification |
|---|---|
| Product model | Product → variants (SKU, per-currency shelf prices — ADR-0038, stock projection from Fulfillment — ADR-0028) → category tree; supply + offer price live on `Offer` (ADR-0028/0047/0059); freeform attributes in JSONB; images by URL. Neutral schema — no supplier-specific fields outside `supplier_ref` JSONB. |
| `ISupplierImporter` | Contract: `ImportRunResult Run(stream/source)` producing upserts + rejections with reasons. v1 implementation: sample-data generator seeding ≥ 10k SKUs. Import runs are persisted (read/accepted/rejected counts) for the admin dashboard. |
| Search | `ISearchProvider` v1 = Postgres: tsvector (weighted title/brand/description) + pg_trgm for typos + JSONB attribute filters + category scoping. Emits `ProductUpserted`/`OfferChanged` events that feed other services' read copies. |

## Ordering service

| Feature | Specification |
|---|---|
| Cart | Anonymous, keyed by cart cookie; merged into user cart on login. Line items snapshot price at add-time; re-validated against Catalog copy at checkout. |
| Checkout saga | State machine: `AwaitingPayment → Confirmed | Cancelled` on `PaymentSucceeded` / `PaymentFailed` / timeout; publishes `OrderConfirmed`/`OrderCancelled`. Timeout + compensation on payment failure. Address + email captured for guests. |
| Per-line fulfillment source | Every line item carries a typed `FulfilmentType` (`Unassigned` allowed) + `BillingMode` + resolved `SupplierId`, resolved from the line's Offer (ADR-0028, `BuildingBlocks.Contracts.Supply`) — this replaced the MVP `FulfillmentSource` enum (`Unassigned`/`Dropship`/`OwnWarehouse`). |
| `ITaxStrategy` | Lives in Ordering, configured per storefront (ADR-0038/0055): storefront rate (inclusive/exclusive), home regime, zero, EU OSS (ADR-0063 P1b). Stripe Tax is not used. *(MVP: flat home-rate placeholder.)* |
| Order projection | Order history view holds copied product names/images (event-fed) — order pages never call Catalog. |

## Payments service

| Feature | Specification |
|---|---|
| Double-entry ledger | Accounts (cash-stripe, sales, refunds, fees, tax-collected…), journal entries with ≥ 2 balanced lines; append-only; DB constraint enforces balance. Source of truth for all money facts. |
| `IPaymentProvider` | Adapters resolve through the keyed `IPaymentProviderRegistry` (mock/stripe/polar/paypal/afterpay) with fail-closed LocalMock/Sandbox/Production modes (ADR-0039). Only Stripe (Payment Intents; cards + Apple/Google Pay) is production-ready; Polar/PayPal/Afterpay are skeletons; Adyen not built. Operations: create-intent, capture, refund (full/partial), parse-webhook, plus customers/setup intents/saved methods and off-session charges (renewals/usage). |
| Webhooks | Provider-signature-verified (secrets from the webhook-secret registry), deduplicated by provider event ID into an inbox table, then processed idempotently; reconciles intent state with saga expectations. |
| Refunds | Executed only via refund saga from Support (or admin-initiated). Ledger reversal entry + Stripe refund + Xero posting. |
| Xero sync | Nightly job posts one summary journal per day (sales, refunds, Stripe fees, payouts as lines) + individual postings per refund/dispute. OAuth2 with token refresh; retry with backoff; sync state persisted. Respects rate limits (60/min, 5k/day). *(Journal job, builder and refund-posting consumer exist; OAuth2/token refresh/rate-limit handling is **not implemented yet** — `LoggingXeroClient` is registered until the real client is connected, launch gate.)* |
| Post-MVP additions | Payment accounts + webhook-secret registry, supplier payouts, chargebacks, subscriptions/renewals + dunning, usage charges, saved cards (ADR-0039/0041/0057). |

## Fulfillment service

| Feature | Specification |
|---|---|
| Order intake | Consumes `OrderConfirmed`; creates shipment records grouped by per-line fulfilment type / supplier. |
| Inventory & quotes *(post-MVP, ADR-0028)* | Single stock owner: inventory + reservations + append-only movement ledger; carriers (tenant default + per-storefront override, `CredentialRef` only); shipping quotes with expiry/revalidation/fallback; warehouse collect (ADR-0049). |
| Supplier forwarding | Dropship forwarding behind `ISupplierOrderProvider` (Fake provider until a supplier signs; ADR-0028) — a real supplier API/email flow plugs in there. |
| Tracking | Tracking number entry (admin) → `TrackingAssigned` event → customer email + order page update. |

## Support service

| Feature | Specification |
|---|---|
| Tickets | Order-linked, typed reasons (`WhereIsIt`, `Damaged`, `RefundRequest`, `Other`), message thread, email notifications both ways. No chat/SLA/assignment. |
| RMA state machine | `Requested → (AwaitingReturn) → RefundPending → RefundIssued | RefundFailed`, or `Denied`. Approval (admin) triggers the refund saga to Payments. Partial refunds supported per line item. |

## Gateway (YARP)

Routes `/api/{service}/*`, validates session cookie via Identity (cached), mints short-lived internal claims JWT, applies per-IP and per-session rate limits, strips internal headers from inbound requests. Internal services bind to localhost/private network only.

## Storefront (Next.js) & Admin (Blazor Server)

- **Storefront:** SSR product/category/search pages (SEO), cart and checkout flow, account area (orders, addresses, RMA requests), Stripe Elements/Payment Element for card entry. Tailwind-based design system — "great graphic UX" is an explicit requirement.
- **Admin:** catalog CRUD, import-run dashboard, order list/detail (payment + per-line fulfillment + tickets), RMA queue with approve/deny/refund actions. Admin role claim required; separate subdomain + IP allowlist.
- **Since the MVP:** the admin also covers RBAC, storefronts/commerce ops, promotions, offers, suppliers, carriers, payment accounts, subscriptions, ledger/financials, Mission Control, Xero mappings and reviews; a generic **SupplierPortal** (Blazor Server, :5300, ADR-0027/0047) and an installable **CLI** (`src/Cli`, gateway-only, ADR-0026) exist.

## Notifications worker

Consumes domain events → transactional email via `IEmailSender` (verification, password reset, order confirmation, shipment/tracking, RMA state changes). Provider configurable; templates versioned in repo.
