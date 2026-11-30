# 8. Technology Stack

## Backend

| Technology | Choice | Justification |
|---|---|---|
| Runtime | **.NET 10 (LTS)** / C# | Owner's stack; LTS for a long-lived codebase |
| Web framework | ASP.NET Core (minimal APIs per service) | One small API surface per service |
| ORM | **EF Core 10** + **Npgsql** | Migrations per service; MassTransit outbox integrates with EF |
| Database | **PostgreSQL 18** — one container, one database per service | Hard service isolation with single-container ops; FTS + pg_trgm + JSONB cover search and attributes without extra engines |
| Messaging | **RabbitMQ** + **MassTransit v8** | Canonical .NET stack (pinned to 8.x — v9+ is commercially licensed): saga state machines, EF transactional outbox, retries, scheduling — the distributed patterns are the learning goal |
| Gateway | **YARP** | Reverse proxy as code in C#; custom session-validation middleware possible |
| Password hashing | **Argon2id** via `Konscious.Security.Cryptography.Argon2` | Custom auth *flows*, never custom crypto |
| Payments | **Stripe.net** (Payment Intents, test mode) | Production-ready rail behind the keyed `IPaymentProviderRegistry` (ADR-0039); Mock + Polar/PayPal/Afterpay skeletons alongside |
| Accounting | **Xero API** behind `IXeroClient`; client choice deferred to company registration (`LoggingXeroClient` until then — launch gate) | Nightly journals + per-refund postings |
| Observability | **OpenTelemetry** (.NET SDK; MassTransit + ASP.NET Core instrumentation) | One trace per checkout across all services; → OTel collector → self-hosted LGTM (Loki/Grafana/Tempo/Mimir, ADR-0065); Faro RUM; GlitchTip error inbox (ADR-0067); Pyroscope profiles (ADR-0068) |
| Testing | **xUnit**, **Testcontainers for .NET**, MassTransit test harness | Integration tests against real Postgres/RabbitMQ; ledger invariant tests (DB constraint + balance assertions); Playwright E2E suites (storefront/admin/supplier) |

## Frontend

| Technology | Choice | Justification |
|---|---|---|
| Storefront | **Next.js (App Router, SSR)** + TypeScript; package manager pnpm (ADR-0070) | SEO for thousands of product pages; best UI ecosystem for "great graphic UX" |
| Styling/UI | Tailwind CSS 4 with in-repo components (`docs/reference/components.md`); no component library | Polished consumer UX with low custom-CSS burden |
| Payments UI | Stripe Payment Element | Card data never touches our servers (SAQ-A scope) |
| Admin / SupplierPortal | **Blazor Server** (.NET 10) — Admin :5200, SupplierPortal :5300 (ADR-0027); plus the .NET global-tool CLI (`src/Cli`, ADR-0026) | All-C# internal tooling; stateful model fine for few staff users; its weaknesses (SEO, first load) don't matter internally |

## Infrastructure (v1)

| Concern | Choice |
|---|---|
| Local infra | `docker-compose.infra.yml`: Postgres 18, RabbitMQ 4 (management UI), Valkey 8 (ADR-0044), plus the `portals` profile (Kafka 3.9 — ADR-0034, Kafka UI, pgAdmin, redis-exporter, GlitchTip) and borrowed LGTM/Pyroscope — all-or-nothing via `scripts/lib/infra.sh` |
| Local services | Bare `dotnet run` per service (fast inner loop, full debugger); Next.js dev server |
| Containerization | Dockerfile per service; containerized launch (`scripts/launch.sh`, docker-compose.yml, EF-bundle migrator, ADR-0021); compose-smoke CI job; images stamped with release identity (ADR-0064) |
| Orchestration | Helm chart `deploy/helm/3commerce` (+ observability set), kind-deploy CI job (ADR-0021); optional PgBouncer (ADR-0032). Managed cluster = launch gate |
| Streaming / cache / scheduling | Kafka (Confluent.Kafka, ADR-0034), Valkey (ADR-0044), Quartz via MassTransit.Quartz |
| Secrets (local) | .NET user-secrets + `.envrc` (direnv); never committed |

## Pinned conventions

- One solution (`3commerce.sln`); each service = `Api` + `Domain` + `Infrastructure` projects + test project.
- Shared `BuildingBlocks.Contracts` package holds **message contracts only** (records, versioned additively); `BuildingBlocks.Infrastructure` holds outbox/OTel/auth plumbing. No shared domain logic.
- All money represented as `long` minor units + ISO currency code (no `decimal` arithmetic on money paths without explicit rounding rules; never `double`).
- IDs: UUIDv7 primary keys (time-ordered, index-friendly in Postgres).

## Third-party services summary

| Service | Mode | Notes |
|---|---|---|
| Stripe | Test mode only until legal entity exists | Live keys are a launch task |
| Xero | Demo company org | Real org requires registration |
| Email provider | Sandbox/dev domain | Behind `IEmailSender`; provider choice deferred, any transactional SMTP/API provider fits |
