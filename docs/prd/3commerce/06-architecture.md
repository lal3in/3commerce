# 6. Core Architecture & Patterns

## High-level approach

Thirteen C# microservices (the six original capability services, Entity master data, and the Marketing/Pricing/Audit/Workflow/Entitlement/Usage services extracted in ADR-0030) cut along **business capability seams** (not entities), communicating **async-first** over RabbitMQ via MassTransit, each owning its own PostgreSQL database. A YARP gateway is the single public origin. Microservices were chosen explicitly for distributed-systems learning value, with the acknowledged cost of solo-dev complexity; the compensating rule is *simple inside each service*.

```
                ┌────────────────────┐   ┌─────────────────────┐
                │ Next.js storefront │   │ Blazor Server admin │
                │       (SSR)        │   │ (subdomain + IP ACL)│
                └─────────┬──────────┘   └──────────┬──────────┘
                          │  HTTPS (cookie auth)    │
                       ┌──▼─────────────────────────▼──┐
                       │   YARP Gateway (C#)           │
                       │ session validation, rate limit│
                       │ → internal signed claims      │
                       └──┬────┬────┬────┬────┬────┬───┘
                          │    │    │    │    │    │   REST (sparse, queries only)
   ┌──────────┐ ┌─────────▼┐ ┌─▼──────┐ ┌▼───────┐ ┌▼──────────┐ ┌▼────────┐
   │ Identity │ │ Catalog  │ │Ordering│ │Payments│ │Fulfillment│ │ Support │
   │  (auth)  │ │(products,│ │ (cart, │ │(ledger,│ │ (supplier │ │(tickets,│
   │          │ │ search,  │ │checkout│ │ Stripe,│ │ orders,   │ │  RMA)   │
   │          │ │importers)│ │  saga) │ │  Xero) │ │ tracking) │ │         │
   └────┬─────┘ └────┬─────┘ └───┬────┘ └───┬────┘ └─────┬─────┘ └────┬────┘
        │            │           │          │            │            │
        └────────────┴───────────┴────┬─────┴────────────┴────────────┘
                                      │ events (MassTransit)
                              ┌───────▼────────┐      ┌──────────────────┐
                              │   RabbitMQ     │      │ PostgreSQL (one  │
                              └────────────────┘      │ container, one DB│
                                                      │ per service)     │
                                                      └──────────────────┘
```

> The diagram shows the MVP core. The full topology adds the Entity service and the six extracted services (ADR-0027/0030), the SupplierPortal (Blazor, :5300), the gateway-only CLI (ADR-0026), the Kafka durable stream lane (ADR-0034) and Valkey (ADR-0044).

## Service responsibilities

| Service | Owns | Key flows |
|---|---|---|
| **Identity** | users, credentials (Argon2id), sessions, email verification/reset tokens; since MVP also tenants/principals, RBAC + PDP, MFA, service accounts (ADR-0023/0025/0026) | login, session introspection for gateway, guest→account conversion |
| **Catalog** | products, variants, categories, JSONB attributes, import runs, search index; since MVP also storefronts, offers (ADR-0028), promotions/coupons (ADR-0051/0052), reviews | `ISupplierImporter` ingestion, FTS search, browse |
| **Ordering** | carts (anonymous + user), orders, line items **with per-line fulfillment source**, checkout saga state | cart ops, checkout saga orchestration, order history projection |
| **Payments** | double-entry ledger (source of truth), payment intents, refunds, webhook inbox, Xero sync state; since MVP also payment accounts/provider registry, subscriptions + saved cards, supplier payouts (ADR-0039/0041/0057) | authorize/capture/refund, webhook reconciliation, nightly Xero journals |
| **Fulfillment** | shipments, supplier order forwarding, tracking numbers; since MVP also inventory + reservations + movement ledger, carriers, shipping quotes, dropship (ADR-0028) | reacts to `OrderConfirmed`, emits `ShipmentCreated`/`TrackingAssigned` |
| **Support** | tickets, RMA state machine | RMA: `Requested → (AwaitingReturn) → RefundPending → RefundIssued | RefundFailed`, or `Denied` (kicks refund saga) |
| **Entity**, **Marketing**, **Pricing**, **Audit**, **Workflow**, **Entitlement**, **Usage** *(delivered post-MVP, ADR-0027/0030)* | master data (legal entities, suppliers, currency registry); promotions content + analytics; pricing; read-only audit projection; jobs/approvals; digital entitlements; usage metering | see [Delivered beyond MVP](./12-implementation-phases.md#delivered-beyond-mvp) |
| **Invoicing** *(post-MVP, [ADR-0063](../../adr/0063-customer-tax-invoices-and-credit-notes.md) phase 1 — not built yet)* | customer tax documents (invoices, credit notes), numbering series, jurisdiction profiles, rendered artifacts | issue on capture/settlement/refund, render + deliver, register export, reconciliation to ledger |

Notifications/email is a **worker** consuming events (with its own `notifications_db`), not a capability service.

## Repository layout

The maintained layout lives in `AGENTS.md` § "Project Structure" (the MVP-era sketch of six services + gateway + worker + storefront + admin was replaced because the repo now also holds Entity, Marketing, Pricing, Audit, Workflow, Entitlement and Usage services, SupplierPortal, Cli, the Observability building block, `deploy/`, `scripts/` and `tools/`).

Shared code is limited to **message contracts and infrastructure plumbing** — never domain logic. Domain duplication between services is accepted over coupling.

## Key patterns and rules

1. **Async-first events; sparse sync queries.** State changes propagate via events. Synchronous REST/gRPC between services is allowed only for read-time queries that cannot be projection-fed, and never inside a saga step.
2. **Transactional outbox everywhere.** Every "write DB + publish event" uses MassTransit's EF Core outbox — no dual-write bugs by construction.
3. **Sagas for money-adjacent flows.** Checkout and refund are MassTransit state machines (orchestration, living in Ordering and Support→Payments respectively) with explicit compensation steps and timeouts.
4. **Idempotent consumers.** Every consumer tolerates redelivery (inbox/dedup by message ID). Stripe webhooks are deduplicated by event ID.
5. **Database-per-service, hard isolation.** One Postgres container, one database per service (13 service DBs + `notifications_db`, `infra/postgres/init-databases.sql`), each service's tables in a named schema (ADR-0022), one DbContext + migration history per service. **No cross-database joins.** Cross-service display data (e.g. product names on orders) is copied locally via events at write time.
6. **Edge-stateful, internally-stateless auth.** Gateway validates the opaque cookie against Identity (with short-lived cache), then forwards a short-lived signed JWT of claims; services verify the signature only. See [09-security-configuration.md](./09-security-configuration.md).
7. **Interfaces at the four known change points only:** `ISupplierImporter`, `IPaymentProvider`, `ITaxStrategy`, `ISearchProvider` — in v1 one implementation each; since then `IPaymentProvider` resolves through a keyed registry with several adapters (ADR-0039), `ITaxStrategy` has four per-storefront strategies (ADR-0038/0063), and the ADR-0028 supply seams (`ISupplyStrategy`, `ICarrierRateProvider`, `ISupplierOrderProvider`) plus `IEmailSender`/`IXeroClient` were added.
8. **Ledger invariant.** Every ledger transaction balances (Σ debits = Σ credits) — enforced by a database constraint and balance-assertion tests.
9. **Observability by default.** OpenTelemetry traces propagate via gateway headers and MassTransit message headers; one checkout = one trace.

## Local development

- Services run bare (`dotnet run` × 13 + gateway + worker + frontends via `scripts/dev-up.sh`); the all-or-nothing infra set runs in containers (`docker-compose.infra.yml`, `scripts/lib/infra.sh`).
- Kubernetes: Helm chart `deploy/helm/3commerce`, validated on kind in CI (ADR-0021); a managed cluster is a launch gate. Dockerfiles are maintained per service.
- Patterns added since the MVP (see the ADR index): multi-tenancy + PostgreSQL RLS (ADR-0023/0024), PDP/PEP authorization (ADR-0025), two-lane messaging (ADR-0034), one-queue-per-consumer naming (ADR-0060), bus-before-port startup (ADR-0061); the gateway session cache is Valkey-backed (ADR-0044).
