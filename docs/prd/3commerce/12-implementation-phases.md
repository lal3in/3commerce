# 12. Implementation Phases

Solo-dev estimates at sustainable part-time pace; the microservices premium (~3–5× over a monolith) was accepted knowingly for its learning value. Phases end at demonstrable, testable milestones.

## Phase 1 — Skeleton & spine (≈ 2–3 weeks)

**Goal:** all infrastructure patterns proven on trivial functionality, so no later phase fights plumbing.

**Deliverables**
- ✅ Solution layout: 6 service stubs + gateway + Notifications worker + `BuildingBlocks` (contracts, outbox, OTel, internal-claims auth) *(historical; since extended to 13 services — ADR-0030)*
- ✅ `docker-compose.infra.yml` (Postgres 17, RabbitMQ + management UI) *(historical; now Postgres 18 and the all-or-nothing infra set)*
- ✅ MassTransit + EF outbox wired end-to-end with one ping-pong event between two services
- ✅ YARP routing `/api/{service}/*`; OpenTelemetry trace spanning gateway → service → consumer
- ✅ CI: build, test, Dockerfile build per service

**Validation:** one HTTP request through the gateway produces a single distributed trace including a RabbitMQ hop; killing the consumer and restarting redelivers via outbox.

## Phase 2 — Identity & Catalog (≈ 3–4 weeks)

**Goal:** users can exist and products can be found.

**Deliverables**
- ✅ Identity: register/login/logout, Argon2id, sessions, email verification + password reset (via Notifications), roles; gateway session validation + internal claims minting; lockout/rate limits
- ✅ Catalog: product/variant/category schema, `ISupplierImporter` + sample importer seeding ≥ 10k SKUs, import-run tracking
- ✅ Search: tsvector + pg_trgm + JSONB filters behind `ISearchProvider`
- ✅ Storefront v0: Next.js with SSR category/product/search pages against the gateway

**Validation:** FR-1, FR-2, FR-8 pass; NFR-5 (search p95 < 500 ms at 10k SKUs) measured; NFR-6 cookie/hashing tests green.

## Phase 3 — Money: checkout saga, ledger, refunds (≈ 4–6 weeks) — *the hard phase*

**Goal:** a cent can move in, around, and back out — correctly, idempotently, observably.

**Deliverables**
- ✅ Ordering: anonymous cart, login merge, checkout saga (state machine + timeouts + compensation), per-line `FulfillmentSource` *(superseded by `FulfilmentType`/`BillingMode`/`SupplierId`, ADR-0028)*, order projections (event-fed product copies)
- ✅ Payments: double-entry ledger (+ balance constraint), Stripe adapter (Payment Intents, test mode), webhook inbox with signature verification + dedup, `ITaxStrategy` flat placeholder *(historical; superseded by the keyed provider registry — ADR-0039 — and per-storefront tax strategies — ADR-0038/0063)*
- ✅ Storefront checkout: Stripe Payment Element, confirmation page, guest→account conversion
- ✅ Refund execution path in Payments (saga-callable), admin-initiated refunds
- ✅ Chaos test: restart Ordering (saga host) mid-payment → saga still reaches Confirmed + balanced ledger *(delivered post-MVP as BL-6, 2026-07; the originally planned kill-Payments variant was not what shipped)*

**Validation:** FR-3–FR-7 pass; NFR-1–NFR-3 enforced by automated tests; a full guest purchase + refund works end-to-end on Stripe test cards.

## Phase 4 — Operations: Fulfillment, Support/RMA, Admin, Xero (≈ 4–5 weeks)

**Goal:** the store can be *run*, not just bought from.

**Deliverables**
- ✅ Fulfillment: shipment records per fulfillment source, tracking assignment → events → emails
- ✅ Support: order-linked tickets, RMA state machine, refund saga wired Support → Payments
- ✅ Blazor Server admin: catalog CRUD, import dashboard, orders, RMA queue, refunds; admin role + subdomain/IP posture
- ✅ Xero: nightly summary journals + per-refund postings, sync-run monitoring behind `IXeroClient` — ⬜ OAuth2 client **not built** (`LoggingXeroClient` registered; launch gate)
- ✅ OWASP ASVS L1 self-audit of Identity; dependency scanning in CI

**Validation:** FR-9–FR-13 pass; the full MVP success scenario (TL;DR metrics) demonstrated start-to-finish; Xero demo org shows balanced daily journal + refund entry matching the ledger *(⬜ pending: not demonstrable until the real OAuth2 client is connected — launch gate)*.

## Delivered beyond MVP

The original four phases above are the MVP record. After them the owner expanded the product into a multi-tenant platform; everything below is built (code + tests) unless marked otherwise. Phase plans live in `.ai-shared/plans/`; the full ADR list is `docs/adr/adr_index.md`; status is `.ai-shared/PROJECT_STATE.md`.

| Area | What exists | ADRs |
|---|---|---|
| Strict multi-tenancy | A tenant is one legal operating business; tenant-owned rows carry `TenantId` and are isolated by PostgreSQL RLS (FORCE, non-superuser role) plus app checks; principals span tenants | [0023](../../adr/0023-strict-multi-tenancy.md), [0024](../../adr/0024-tenant-isolation-postgres-rls.md), [0022](../../adr/0022-named-schema-per-service.md) |
| AuthZ | Central PDP in Identity + service PEPs; fully dynamic admin-defined RBAC over a code-defined permission registry; MFA/TOTP with tenant policy | [0025](../../adr/0025-pdp-pep-dynamic-rbac.md) |
| Entity service, SupplierPortal, CLI | Entity master data (legal entities, suppliers, currency registry); generic Blazor SupplierPortal (:5300); installable gateway-only .NET CLI with service accounts | [0026](../../adr/0026-service-accounts-and-cli.md), [0027](../../adr/0027-entity-service-master-data-boundary.md), [0047](../../adr/0047-storefront-scoped-active-window-offer-price.md), [0048](../../adr/0048-supplier-approval-gated-offer-availability.md), [0049](../../adr/0049-warehouse-collection-and-supplier-recorded-delivery.md) |
| Seven extracted/added services (13 total) | Entity plus Marketing, Pricing, Audit, Workflow, Entitlement and Usage, extracted from the original six | [0030](../../adr/0030-deferred-services-extracted.md), [0029](../../adr/0029-phase-6-compliance-ops-primitives.md) |
| Composable supply | Offers (product/variant x supplier), warehouse inventory + reservations + movement ledger, dropship forwarding (Fake-first), shipping quotes; carrier seam is delivered but **carrier APIs are placeholders — real clients are a launch gate** | [0028](../../adr/0028-product-supply-profiles-composable-supply.md), [0042](../../adr/0042-physical-shipping-carriers-and-product-type-policy.md), [0043](../../adr/0043-storefront-scoped-carriers-payments-and-go-live-gate.md), [0050](../../adr/0050-per-country-ship-rules-and-ship-to-allowlist.md) |
| Commerce | Per-storefront currency and per-currency shelf prices, currency registry with variable decimals, per-currency per-storefront ledger, threshold promotions and coupon codes, storefront-wide discounts, reviews + ratings (PRs #131/#154) | [0038](../../adr/0038-per-currency-shelf-prices-and-tax-entry.md), [0040](../../adr/0040-per-currency-per-storefront-ledger.md), [0046](../../adr/0046-currency-registry-and-variable-decimal-money.md), [0051](../../adr/0051-threshold-promotions-and-combinability.md), [0052](../../adr/0052-coupon-codes-and-redemption-limits.md), [0053](../../adr/0053-storefront-wide-items-discount.md) |
| Payments | Keyed provider registry (Stripe live-capable; Polar/PayPal/Afterpay sandbox skeletons), payment accounts, supplier payouts, chargebacks, subscriptions/renewals/dunning, usage billing and entitlements | [0039](../../adr/0039-payment-provider-architecture.md), [0041](../../adr/0041-per-store-order-costs-chargebacks-and-estimated-margin.md), [0057](../../adr/0057-subscription-renewal-price-and-introductory-promotions.md) |
| Tax | Phase 0 of customer tax invoicing: per-line tax facts, EU OSS strategy, seller tax identity, buyer identity at checkout, renewal/usage tax. Invoicing service (phase 1) **not built** | [0063](../../adr/0063-customer-tax-invoices-and-credit-notes.md), [0055](../../adr/0055-discounted-refund-basis-and-storefront-scoped-tax.md) |
| Messaging | Second, durable Kafka stream lane alongside RabbitMQ; one-queue-per-consumer naming; bus-before-port startup | [0034](../../adr/0034-two-lane-messaging-event-streaming.md), [0060](../../adr/0060-unique-receive-endpoint-per-service.md), [0061](../../adr/0061-services-wait-for-their-bus-before-serving.md) |
| Platform ops | Valkey sessions/rate-limit/idempotency, YARP production hardening, optional PgBouncer, Helm chart validated on kind in CI, containerized launch, release flow develop to test to main | [0044](../../adr/0044-self-hosted-redis-cache-ratelimit-idempotency.md), [0031](../../adr/0031-yarp-production-hardening.md), [0032](../../adr/0032-pgbouncer-connection-pooling.md), [0021](../../adr/0021-containerized-launch.md), [0058](../../adr/0058-branching-and-release-promotion.md), [0064](../../adr/0064-release-identity-on-telemetry.md) |
| Observability | Self-hosted LGTM + OTel collector, browser/SSR telemetry, GlitchTip error inbox, Pyroscope profiling, deploy markers + SLO dashboards, Admin Mission Control | [0065](../../adr/0065-self-hosted-lgtm-telemetry-alerting-and-browser-rum.md), [0066](../../adr/0066-storefront-browser-and-ssr-telemetry.md), [0067](../../adr/0067-glitchtip-error-inbox.md), [0068](../../adr/0068-continuous-profiling-pyroscope.md), [0069](../../adr/0069-deploy-markers-and-slo-dashboards.md) |
| Tooling | Storefront package manager is pnpm | [0070](../../adr/0070-storefront-package-manager-pnpm.md) |

The original-MVP conformance review (21/21 FR/NFR met) is `docs/reviews/prd-vs-implementation.md` (refresh 2026-07-11).

## Post-MVP — still not scheduled

Company registration → live Stripe keys, a real Xero org + OAuth2 client, the first real supplier (importer + order provider), real carrier API clients, a managed cluster, and Invoicing phase 1 (see the launch gates in [Appendix B](./15-appendix.md#b-open-business-blockers-launch-gates-not-build-gates)); then [13-future-considerations.md](./13-future-considerations.md). The Kubernetes learning track is done to the kind/CI level (ADR-0021), and most of the "real tax strategy" is built (EU OSS, per-storefront regimes); TEDB verification of the EU rate table is pending.
