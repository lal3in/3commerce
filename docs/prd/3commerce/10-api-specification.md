# 10. API Specification

All public traffic goes through the YARP gateway at a single origin. Convention: `/api/{service}/{resource}`. Auth column: 🔓 anonymous, 🔐 session cookie, 👑 admin/master role plus the endpoint's permission (ADR-0025), 🏭 supplier (SupplierPortal).

> This is the v1 surface contract — detailed request/response schemas live with the code (OpenAPI per service); examples below set the conventions.

## Identity — `/api/identity`

| Method | Path | Auth | Purpose |
|---|---|---|---|
| POST | `/register` | 🔓 | Create account (email, password) → sends verification email |
| POST | `/login` | 🔓 | Sets session cookie |
| POST | `/logout` | 🔐 | Revokes session |
| POST | `/verify-email` | 🔓 | Single-use token |
| POST | `/password-reset/request` · `/password-reset/confirm` | 🔓 | Reset flow; revokes all sessions on confirm |
| GET/PUT | `/me` | 🔐 | Profile |
| GET/POST/PUT/DELETE | `/me/addresses` | 🔐 | Saved addresses |
| POST | `/convert-guest` | 🔓 | Token from order email + password → account with orders attached |

*(Session introspection is internal-only: gateway ↔ Identity, not routed publicly.)*

## Catalog — `/api/catalog`

| Method | Path | Auth | Purpose |
|---|---|---|---|
| GET | `/products?q=&category=&attrs=&page=` | 🔓 | Search (FTS + trigram) and filtered browse |
| GET | `/products/{slug}` | 🔓 | Product detail (SSR data source) |
| GET | `/categories` | 🔓 | Category tree |
| POST/PUT/DELETE | `/admin/products...` | 👑 | Catalog CRUD |
| GET | `/admin/import-runs` | 👑 | Import monitoring |
| POST | `/admin/import-runs` | 👑 | Trigger importer |

## Ordering — `/api/ordering`

| Method | Path | Auth | Purpose |
|---|---|---|---|
| GET/POST | `/cart` · `/cart/items` | 🔓 | Cart (anonymous via cart cookie; merged on login) |
| PUT/DELETE | `/cart/items/{productId}[/{variantId}]` | 🔓 | Update/remove line (also `GET /cart/summary`, ADR-0054) |
| POST | `/checkout` | 🔓 | Starts checkout saga → returns order ID + Stripe client secret |
| GET | `/orders` | 🔐 | Order history |
| GET | `/orders/{id}` | 🔐 | Order detail (customer-only) |
| GET | `/orders/{id}/status` | 🔓 | Status polling for guest confirmation. **Guest signed order links are not built** — a pre-launch item (Appendix B.7, tracker `guest_signed_order_links`) |
| GET | `/admin/orders...` | 👑 | Order management views |

### Example: `POST /api/ordering/checkout`

```jsonc
// Request
{
  "email": "shopper@example.com",          // required for guests
  "shippingAddress": { "name": "...", "line1": "...", "city": "...", "country": "DE", "postcode": "..." }
}
// 201 Response (flat body; amounts in minor units)
{
  "orderId": "0190a1b2-...",               // UUIDv7
  "clientSecret": "pi_..._secret_...",
  "netMinor": 4999, "discountMinor": 0, "shippingMinor": 499, "taxMinor": 950, "grossMinor": 6448,
  "currency": "EUR",
  "message": null,
  "freeShippingApplied": false,
  "appliedPromotionIds": [],
  "couponCode": null
}
```

## Payments — `/api/payments`

| Method | Path | Auth | Purpose |
|---|---|---|---|
| POST | `/webhooks/{provider}` | 🔓 (signature-verified) | Provider events (per-provider verification via the registry, ADR-0039); idempotent by event ID |
| GET | `/admin/ledger/accounts` · `/admin/ledger/entries` | 👑 | Ledger inspection |
| POST | `/admin/refunds` | 👑 | Admin-initiated refund (also reachable via Support RMA saga) |
| GET | `/admin/xero/sync-runs` | 👑 | Xero sync status |

## Fulfillment — `/api/fulfillment`

| Method | Path | Auth | Purpose |
|---|---|---|---|
| GET | `/admin/shipments?orderId=` | 👑 | Shipments grouped by per-line fulfilment type / supplier |
| POST | `/admin/shipments/{id}/tracking` | 👑 | Assign tracking → emits event → customer email |

## Support — `/api/support`

| Method | Path | Auth | Purpose |
|---|---|---|---|
| POST | `/tickets` | 🔐 | Open order-linked ticket (typed reason). Customer account required — guest ticket access via signed order links is **not built** (pre-launch item, Appendix B.7, tracker `guest_signed_order_links`) |
| GET | `/tickets` · `/tickets/{id}` | 🔐 | My tickets / thread |
| POST | `/tickets/{id}/messages` | 🔐 | Reply |
| POST | `/rma` | 🔐 | Request refund/return for an order's lines (creates RMA; refundable lines from `GET /orders/{orderId}/lines`; attachments `POST /tickets\|rma/{ownerId}/attachments`) |
| GET | `/admin/rmas?state=Requested` | 👑 | RMA queue |
| POST | `/admin/rmas/{id}/approve` · `/deny` | 👑 | Approve triggers refund saga; idempotent |

## Cross-cutting conventions

- **Errors:** RFC 7807 `application/problem+json` everywhere.
- **Money:** integer minor units + ISO 4217 currency code in every payload.
- **Idempotency:** mutating money endpoints accept an `Idempotency-Key` header.
- **Pagination:** public search uses `?page=&pageSize=` (default 24, max 100) with `X-Total-Count`; admin lists return a capped page (≤ 200) without a total.
- **Versioning:** none in v1 (single first-party client); message contracts version additively.
- **Internal claims header** (`X-Internal-Claims` JWT) is gateway-minted and stripped from inbound public requests.
