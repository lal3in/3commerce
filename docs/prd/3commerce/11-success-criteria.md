# 11. Success Criteria

## MVP success definition

The MVP is done when a shopper can find a product among ≥ 10,000 seeded SKUs, buy it as a guest with a Stripe test card, receive confirmation and shipping emails, and get a refund through the RMA flow — with every step traversing the services via RabbitMQ, the ledger balanced to the cent, and the corresponding Xero journals produced behind `IXeroClient` (posting to a demo org once the OAuth2 client is connected — launch gate).

## Functional requirements

- ✅ **FR-1** Catalog import seeds ≥ 10,000 SKUs via `ISupplierImporter`, with per-run accepted/rejected counts visible in admin.
- ✅ **FR-2** Search returns typo-tolerant (`pg_trgm`), attribute-filterable results.
- ✅ **FR-3** Anonymous cart persists across visits (cookie) and merges into the user cart on login.
- ✅ **FR-4** Guest checkout completes with email + shipping address only; no forced registration.
- ✅ **FR-5** Checkout runs as a MassTransit saga reaching a terminal state (`OrderConfirmed`/`OrderCancelled`) in all payment outcomes (success, declined, timeout).
- ✅ **FR-6** Every order line item carries a typed `FulfilmentType` (`Unassigned` allowed) + `BillingMode` + resolved `SupplierId` (ADR-0028).
- ✅ **FR-7** Guests can convert to accounts post-purchase; prior orders attach to the account.
- ✅ **FR-8** Accounts support email verification, password reset, addresses, and order history.
- ✅ **FR-9** Customers open order-linked tickets; RMA flows `Requested → (AwaitingReturn) → RefundPending → RefundIssued | RefundFailed`, or `Denied`.
- ✅ **FR-10** Approved RMA executes the refund saga: ledger reversal + Stripe refund + Xero posting (*Xero leg via `LoggingXeroClient` until the OAuth2 client is connected*); double-approval has no double effect (idempotent).
- ✅ **FR-11** Nightly Xero job posts one balanced summary journal per day with sales, refunds, and fee lines (*built behind `IXeroClient`; posts to the logging client until registration*).
- ✅ **FR-12** Admin (Blazor) supports catalog CRUD, order inspection, import monitoring, RMA queue, refund issuing — gated by admin role + RBAC permissions (ADR-0025).
- ✅ **FR-13** Transactional emails fire on: verification, reset, order confirmation, tracking assignment, RMA state changes.

*Note: the platform expansion after the MVP (multi-tenancy/RLS isolation, RBAC, subscriptions/usage billing, promotions, multi-currency) has no FR/NFR rows here; §11 stays the MVP contract (tenant isolation is pinned by RLS tests such as `IdentityUsersRlsTests`).*

*Post-MVP — customer tax documents ([ADR-0063](../../adr/0063-customer-tax-invoices-and-credit-notes.md), in scope since 2026-11-15; ⬜ = not met yet):*

- ⬜ **FR-14** Every confirmed order / settled renewal / usage charge produces exactly one tax document at capture.
- ⬜ **FR-15** Every completed refund produces one credit note referencing the original invoice, never exceeding the remainder; chargebacks flag, never auto-credit.
- ⬜ **FR-16** Shoppers download their tax documents; operators search/re-send/export; series/profile changes audited.
- ⬜ **FR-17** A storefront cannot go live in an invoice-requiring jurisdiction without seller tax ID + profile.

## Non-functional requirements

- ✅ **NFR-1 (Ledger invariant)** Every ledger transaction balances; enforced by DB constraint and tests. Zero unbalanced entries, ever.
- ✅ **NFR-2 (Resilience)** Restarting the saga host (Ordering) mid-checkout, while the payment lands, leads the saga to a correct terminal state — verified by the automated chaos test `Checkout_saga_survives_an_ordering_outage_during_payment` (BL-6). Other services rely on durable queues + the outbox (spine test); a per-service kill test is not automated.
- ✅ **NFR-3 (Idempotency)** Replaying any RabbitMQ message or Stripe webhook produces no duplicate side effects — verified by tests.
- ✅ **NFR-4 (Isolation)** No service queries another service's database (no cross-DB connection strings present); cross-service data arrives via events only.
- ✅ **NFR-5 (Performance)** Search p95 < 500 ms and product page SSR p95 < 800 ms locally at 10k SKUs.
- ✅ **NFR-6 (Security)** Cookie flags (`Secure/HttpOnly/SameSite`), Argon2id parameters, gateway header-stripping, and rate limiting verified by tests; Identity self-audited against OWASP ASVS L1 before any live traffic.
- ✅ **NFR-7 (Observability)** One checkout = one OpenTelemetry trace spanning gateway → Ordering → Payments → Notifications.
- ✅ **NFR-8 (Revocation)** Logout/password-reset invalidates sessions within ≤ 60 s everywhere (gateway cache bound).

*Post-MVP — customer tax documents ([ADR-0063](../../adr/0063-customer-tax-invoices-and-credit-notes.md)):*

- ⬜ **NFR-9 (Gapless numbering)** unique, gapless, chronological per series under concurrency/redelivery/crash.
- ⬜ **NFR-10 (Immutability & retention)** issued content immutable (DB-enforced), hash-chained, retained per profile (default 10 y).
- ⬜ **NFR-11 (Reconciliation)** invoice/credit totals reconcile to ledger and tax accounts per storefront/currency/day.

## Quality indicators

- Integration tests (Testcontainers: real Postgres + RabbitMQ) cover the checkout saga, refund saga, and webhook dedup paths.
- Each service builds and runs in isolation; `scripts/dev-up.sh --with-frontends --seed` (infra set + migrate + `dotnet run` × N + frontends + seed) is the complete local setup.
- Message contracts change additively only; no consumer breaks on a contract version bump.

## UX goals

- Storefront feels "boutique-grade": consistent design system, instant search feedback, skeleton loading, no layout shift on product grids.
- Checkout in ≤ 3 screens (cart → details → pay) with Apple/Google Pay one-tap where available.
- A refund request takes a customer < 2 minutes from order page to confirmation email.
