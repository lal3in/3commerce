# 0103 — Keyset paging for unbounded lists, and indexes behind the order lists

Status: Accepted — implemented
Area: API conventions / Ordering / Catalog / Entity / Payments / Support
Decided: audit 2026-12-03 remediation, work package E12 (audit messaging F11, F12; quality "pagination")
Touches: [0022](./0022-named-schema-per-service.md) (schema-qualified raw SQL), [0091](./0091-payments-admin-bound-to-the-callers-tenant.md) and [0093](./0093-admin-surfaces-bound-to-the-acting-tenant.md) (lists are tenant-bound; paging keeps the binding)

## Context

Re-verified on develop `99a53df8`:

- `ordering."Orders"` had only its primary key and `(StorefrontId, PublicOrderNumber)`. `GET /orders` (the customer list) filtered
  by `UserId`, sorted by `CreatedAt` and returned every row (a sequential scan); `GuestOrderAttachConsumer` matched
  `lower("Email")` over orders nobody owns yet (a full scan per verified email); the admin list is hard-capped at 200 with no
  offset, so older orders were unreachable.
- Other lists loaded whole tables: a storefront's product list (all publications plus their products, variants and prices:
  10k products), offers, entities, payout instructions, account balances, the public product reviews (an unauthenticated
  endpoint that read every review), ticket lists, and the admin reviews (silently `Take(200)`).
- The Blazor admin showed whatever came back with no hint that a list was cut off.

## Decision

1. **One paging contract** — `KeysetPaging` in `BuildingBlocks.Infrastructure/Web`: `?cursor=&limit=`. Keyset ("seek") rather than
   offset, so every row is returned exactly once however the table changes between requests, and a deep page costs what the first
   does. The sort is always `(key, id)` — the id breaks ties, so rows sharing a timestamp are neither skipped nor repeated.
   - The response body stays the JSON array it always was; the next page's opaque cursor is the `X-Next-Cursor` response header
     (absent on the last page). That keeps every existing client working: an omitted `limit` keeps the old row count (200 for the
     lists that were capped at 200; 100 for ticket lists; 50 for the customer order list and the public reviews, which were
     unbounded), so a client that ignores the header sees the same first page, now bounded.
   - `limit` is clamped to `1..max` (max 100 for customer/public lists, 200 for admin). A malformed cursor is a 400 problem
     (`BadHttpRequestException`).
   - A cursor is a position only (sort key and id, base64url). It is **not** signed because it grants nothing: every page re-applies
     the caller's own tenant/owner filter (ADR-0091/0093), so a cursor minted for tenant A cannot read A's rows from tenant B (pinned
     by `OrderListPagingTests`).
   - Endpoints page the entity and project afterwards: EF cannot translate an ORDER BY through a record-constructor projection.
     The ledger balances are grouped by the database and sliced in memory by `(currency, account)` (bounded by accounts, not
     entries).
2. **Indexes** on `ordering."Orders"` (migration `OrderListIndexes`, which is the only schema change):
   `IX_Orders_UserId_CreatedAt (UserId, CreatedAt DESC, Id DESC)`, `IX_Orders_TenantId_CreatedAt (TenantId, CreatedAt DESC, Id DESC)`
   and `IX_Orders_GuestEmailLower ON (lower("Email")) WHERE "UserId" IS NULL` (raw, schema-qualified SQL: EF cannot model an
   expression index; the snapshot ignores it). The consumer's `o.Email.ToLower() == email` already translates to `lower("Email")`.
3. **Clients page.** `GatewayClient.GetPageAsync` returns `Page<T>(Items, NextCursor)`; the admin Orders, Reviews, Offers, Entities,
   payout-instruction and storefront-product tables load one page and offer *Load more* with a `Common.Truncated` note when more exist.
   `GatewayClient.GetListAsync` (used for dropdowns and lookups that need the whole set) now follows the cursors, up to 25 pages.
   The storefront account order history is URL state (`/account?orders=<cursor>`, *Older orders* / *Newest orders*).

## Consequences

- Behaviour change worth knowing: storefront products are listed in product-id order (v7 ids: assignment order) instead of by
  title, because the title lives in another table; paging by title would need a join in the keyset.
- The first page of a list is bounded, so a client that used to receive "everything" and does not follow the header now gets the
  first page only. The only such callers in the repo are the admin lookups, which go through `GetListAsync` (follows the header).
- New unbounded lists should use `KeysetPaging`; `docs/reference/api.md` records the convention.

## Tests

`OrderListPagingTests` (admin + customer paging under tenant/owner binding, a cursor replayed by another tenant, bad cursor and
oversized limit, and `EXPLAIN` proving the three indexes serve the customer list, the admin list and the guest attach),
`ProductReviewTests` (public + admin review paging, the aggregate spans every review), `SellerIdentityEndpointTests` (entity
paging with equal names), `KeysetPagingTests` (cursor round trip, malformed cursor, limit clamp, in-memory slice).
