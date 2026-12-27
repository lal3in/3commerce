# Deployment

**Two ways to run the stack:** the **bare-run** inner-loop dev path (ADR-0009 —
`dotnet run` per service, containers for infra only) and the **containerized launch**
(ADR-0021 — all 18 app images + infra via `docker-compose.yml`, graduating to a Helm
chart validated against a `kind` cluster in CI). What is still deferred behind explicit
launch gates: **live Stripe/Xero, a real `ITaxStrategy`, an external pen test, and a real
cloud cluster** (the Helm chart is kind/CI-proven, not yet wired to a managed k8s).

## Containerized launch (compose)

One command brings the whole stack up in containers, repeatably:

```bash
scripts/launch.sh [--fresh|--reuse] [--env dev|prod]
```

| Flag | Effect |
|------|--------|
| `--fresh` | `docker compose down -v` first — drops the Postgres volume so init SQL re-runs, migrations re-apply, catalog is empty: a brand-new deployment. |
| `--reuse` | keep existing data; just (re)launch (default). |
| `--env dev` | committed dev ES256 keys, admin auto-seeded (default). |
| `--env prod` | inject the prod key set (ES256 keypair, admin password, client-IP, storefront-access and MFA keys — minted once into the git-ignored `deploy/.secrets.prod`, **reused on `--reuse`**, re-minted on `--fresh`; rotate with `scripts/rotate-secrets.sh --launch-env`) and **enforce the BL-11 secret gate** (`DevSecretGuard` refuses the committed dev key outside `Development`). Notifications refuses to boot on its logging-only email sender unless you opt in: `NOTIFICATIONS_ALLOW_LOGGING_SENDER=true scripts/launch.sh --env prod`. |

Endpoints once up: gateway `:8080`, storefront `:3000`, admin `:5200`, supplier portal `:5300`. The catalog is
**not** auto-seeded — after a fresh launch, log into the admin **Imports** screen (or
`POST /api/catalog/admin/import-runs` with an admin session) to load the sample SKUs.

How it fits together:

- **`docker-compose.yml`** runs the 18 app images + `rabbitmq`; Postgres is a separate external instance
  (`docker-compose.db.yml`, its own volume) that `launch.sh` starts first and the app connects to, with healthchecks, `depends_on` conditions (services wait for Postgres/RabbitMQ
  healthy **and** the migrator completed), and memory limits.
- **Config** is injected as a hybrid: committed `appsettings.Container.json` per app for host
  wiring (`Host=postgres`, `amqp@rabbitmq`, YARP destinations → service names on `:8080`,
  admin → `gateway:8080`), loaded by `USE_CONTAINER_CONFIG=true` — **decoupled from
  `ASPNETCORE_ENVIRONMENT`** so the dev/prod env (secret gate + admin seeder) stays
  orthogonal. Secrets/env-mode come from `deploy/.env.<env>` (+ a prod overlay for the keys).
- **Migrations** run via `deploy/migrator` — a one-shot image that builds a framework-dependent
  **EF migration bundle** per DB-owning service and applies them before the services start.
  Design-time `DbContext` factories let the bundles build the context without the app host.
- **Schema:** each service's tables (domain + MassTransit outbox/inbox/saga) live in a **named
  schema** within its own database (`<service>.*`, not `public`; ADR-0022). The migration creates
  the schema (`EnsureSchema`); `__EFMigrationsHistory` stays in `public`.
- **Fresh-deploy note:** the Entity service's `EntityChildTablesRls` migration is **idempotent** — it
  guards each `CREATE POLICY` (drop-if-exists / `IF NOT EXISTS`) so a brand-new database applies it cleanly
  and re-applying it never errors on an already-present RLS policy. This unblocks fresh-DB deploys where the
  policies would otherwise collide. (Dev `--fresh` reseeds can still leave stale unrecorded policies — drop
  them and re-migrate; see the dev-stack runbook.)

> **Published ports (audit E6, ADR-0099).** In `docker-compose.yml` the Kafka broker/UI and every observability service
> (collector, Loki, Tempo, Mimir, Pyroscope, Grafana) publish on `127.0.0.1` only, so a compose host does not expose them to
> its network; only the gateway (`8080`), storefront (`3000`), Admin (`5200`) and Supplier Portal (`5300`) are published
> on all interfaces. Catalog's `/ping` diagnostic answers only in Development (or with `Ping:Enabled=true`); elsewhere it is a 404.

## Optional PgBouncer runtime pooling (ADR-0032)

PgBouncer is available as an **optional** runtime connection-pooling overlay before scaling service replicas broadly. It is for long-running app traffic only; EF migration bundles intentionally keep direct `Host=postgres` connections.

```bash
# Bare-run/dev infra path: Kafka + Kafka UI are part of the `portals` profile of the infra compose
# (dev-up.sh starts the whole all-or-nothing infra set, including them).
docker compose -f docker-compose.infra.yml --profile portals up -d kafka kafka-ui

# Full container app path (docker-compose.yml): opt in with the kafka profile.
docker compose --profile kafka up -d
```

> `docker-compose.infra.kafka.yml` (`--profile kafka`) is a legacy overlay kept for ad-hoc use; it duplicates the `kafka` service now defined in `docker-compose.infra.yml` and is not part of the dev-up infra set.

> **The stream lane is not wired yet (audit E11, ADR-0034 amendment):** the Kafka broker and the producer/consumer library exist and are hardened, but no service publishes to or consumes from it today; RabbitMQ carries every message. Treat the broker below as optional infrastructure.

Bare-run Kafka is a single-node KRaft broker reachable from the host on `:29092` (in-network clients use `kafka:9092`); Kafka UI is on `:8090`. In the full-container stack (`docker-compose.yml`, `--profile kafka`) the broker is on `:9092` and Kafka UI on `:8088`. In Helm, production should normally use managed Kafka by setting `kafka.enabled=true`, `kafka.deploy=false`, and `kafka.externalBootstrapServers`; TLS/SASL values can be supplied through `kafka.securityProtocol`, `kafka.saslMechanism`, and `kafka.saslSecret.name`. In-cluster `kafka.deploy=true` is for dev/kind only.

## Redis fast-path lane (ADR-0044)

A self-hosted **Valkey** (BSD-licensed Redis drop-in) is the shared cache / fast-path for three
cross-instance concerns: **distributed gateway rate limiting**, **Payments webhook dedupe**, and an
(off-by-default) **session introspection cache**. It is a cache, never a source of truth — Postgres stays
authoritative and every feature degrades gracefully when Redis is absent or down.

```bash
# Dev infra: Valkey ships as a core service in docker-compose.infra.yml (redis_exporter under `portals`).
docker compose -f docker-compose.infra.yml up -d
```

- **Single node** for dev/CI; **HA (Sentinel/Cluster)** in production (Helm). All keys are TTL'd and
  reconstructable from Postgres, so `volatile-lru` eviction is safe.
- Wire it by setting `ConnectionStrings:Redis`; unset ⇒ every service runs Redis-less unchanged.
- **Off by default**: `RateLimiting:Backend` stays `InMemory` and `Sessions:Cache:Enabled` stays `false`
  until an environment opts in. Enable the session cache only after a security review.
- Server metrics come from `redis_exporter` (scraped by the OTel collector) and app metrics from the
  `3commerce.redis` meter — both feed the provisioned **redis-overview** Grafana dashboard.

## Observability metrics (mt6_13)

Every service exports OpenTelemetry **traces and RED metrics** (request rate / duration / errors for
HTTP in + out) via OTLP whenever `OTEL_EXPORTER_OTLP_ENDPOINT` is set. An opt-in compose profile runs
the backend:

```bash
# deploy/.env.dev already sets OTEL_EXPORTER_OTLP_ENDPOINT=http://otel-collector:4317 (ADR-0065); bare-run gets
# http://localhost:4317 from run-all.sh. dev-up.sh starts the whole LGTM set; by hand:
docker compose --profile observability up -d otel-collector loki tempo mimir prometheus grafana
```

- **OTel Collector** (`otel/opentelemetry-collector-contrib:0.165.0`, ADR-0065): OTLP on `:4317`/`:4318`,
  the **Faro receiver** for browser RUM on `:8027` (the storefront's `/rum` route relays to it; anonymised —
  no identifiers, IP or replay), health on `:13133`. Traces → Tempo, logs → Loki, metrics → Mimir + a
  Prometheus scrape target. Redacts secrets/emails, drops background noise, and labels authentication /
  permission-denied logs `log_category=security` (kept 12 months; other logs 30 days).
- **Grafana** (`:3001`, admin/admin by default — change `GRAFANA_ADMIN_PASSWORD`) provisions the datasources,
  dashboards and **25 alert rules** (5xx > 1 %, p95 latency, `_error` queues, error-log spikes, Valkey, collector
  heartbeat; since ADR-0089 also service down/not ready, Postgres down + connections, RabbitMQ down + alarms, disk,
  outbox backlog, stuck checkouts, unmatched webhooks, orphan refunds, stock shortfalls, payment/refund failures and
  ledger imbalance — `scripts/check-alert-rules.sh` proves they evaluate). Alerts go by email to `ALERT_EMAIL_TO`, set in `deploy/observability/alerting.env` (placeholder `test@test.com`);
  enable sending with `GRAFANA_SMTP_ENABLED=true GRAFANA_SMTP_HOST=host:port GRAFANA_SMTP_USER=…
  GRAFANA_SMTP_PASSWORD=… GRAFANA_SMTP_FROM=…` in your shell before `dev-up.sh`.

**Production (Helm, ADR-0065):** install the self-hosted LGTM set first —
`S3_ENDPOINT=… S3_REGION=… deploy/helm/observability/install-lgtm.sh` (upstream Loki/Tempo/Mimir on object
storage + Grafana with the same dashboards and alert rules; needs the Secrets `lgtm-object-storage`,
`grafana-admin`, `grafana-alerting` — see the script header) — plus, in the app namespace, `postgres-exporter`
(a `pg_monitor` role's password for the Postgres alerts, ADR-0089). `values-prod.yaml` turns on the chart's
collector with `observability.backend=external` and tail sampling (errors, > 800 ms, checkout/payment
routes, 15 % of the rest). `--template` renders the four charts for review without a cluster. Operating
it: [`docs/runbooks/observability.md`](../runbooks/observability.md).

Metrics are ops data, never financial truth; keep Grafana behind admin auth / a private network.

**Publishing preview links (def_5):** signed with `Publishing:PreviewSecret` (Marketing service; dev
default `dev-preview-secret`) — set a real secret in any deployed environment. The `scheduled-publish`
Quartz job sweeps due scheduled publishes every minute (disable with `Scheduling:Enabled=false`).

**Mission-control bus stats (def_6):** the Admin console's Message Bus section reads the RabbitMQ
management API directly (read-only). Configure `MessageBus:ManagementUrl` (dev default
`http://localhost:15672`) and `MessageBus:ManagementUser`/`ManagementPassword` (dev default
guest/guest — set real credentials in any deployed environment). Unreachable management API degrades
to a hint, never an error. MassTransit `*_error` / `*_skipped` queues surface as the dead-letter table.

## Containerized launch (Kubernetes / Helm)

The same topology is packaged as an umbrella Helm chart at **`deploy/helm/3commerce`**:

```bash
# dev (committed keys baked into the images)
helm install 3commerce deploy/helm/3commerce -f deploy/helm/3commerce/values-dev.yaml

# prod (BL-11 gate enforced): create the Secret first
deploy/helm/make-secret.sh | kubectl apply -f -
helm install 3commerce deploy/helm/3commerce -f deploy/helm/3commerce/values-prod.yaml
```

The chart templates Postgres (init-SQL ConfigMap + `emptyDir`), RabbitMQ, the 13 DB-owning services
(each with a per-service EF-bundle **initContainer** that migrates its own DB), the gateway
(+ optional Ingress), the worker, admin, storefront, and supplier portal. Image name == k8s `Service` name ==
container hostname, so the **same `appsettings.Container.json` serves both compose and k8s**.
CI's `kind-deploy` job builds the images, loads them into a `kind` cluster, `helm install
--wait`s, and probes the gateway — so the chart can't silently rot.

## Dockerfiles

All **18** runnable apps have a Dockerfile, built in CI's `docker` matrix
(`.github/workflows/ci.yml`) and run together by the compose/Helm paths above:

- `src/Gateway/Dockerfile`, `src/Workers/Notifications/Dockerfile`, `src/Admin/Dockerfile`, `src/SupplierPortal/Dockerfile`
- `src/Services/{Identity,Catalog,Ordering,Payments,Fulfillment,Support,Entity,Marketing,Pricing,Audit,Workflow,Entitlement,Usage}/Api/Dockerfile`
- `src/Storefront/Dockerfile` (Next.js `output: "standalone"`, non-root)
- plus `deploy/migrator/Dockerfile` (the schema migrator)

The .NET images are a two-stage build (`sdk:10.0` → `aspnet:10.0`, with `curl` for
healthchecks). **The build context must be the repo root** (central package management):

```bash
docker build -f src/Gateway/Dockerfile .
```

## Release identity on telemetry (ADR-0064)

Every span, metric and log of every .NET process (13 services, gateway, Notifications worker) carries **which
release produced it**. Promotions (ADR-0058) fast-forward one tested commit, so the commit SHA *is* the release.

| Resource attribute | Example | Source |
|---|---|---|
| `service.version` | `1.0.0+c1a1c2e` (`-dirty` for an uncommitted bare-run build) | assembly `InformationalVersion` = `$(Version)+$(SourceRevisionId)` |
| `vcs.ref.head.revision` | full 40-char SHA (omitted when the build carries none) | same; `GIT_SHA` → `SourceRevisionId` in `Directory.Build.props`, else the SDK's SourceLink reads `.git` |
| `deployment.environment.name` | `dev` · `test` · `prod` · `ci` | host environment (Development → dev, Staging/Test → test, Production → prod) |
| `service.instance.id` | UUIDv7 | one per process, shared by traces, metrics and logs |

An explicit `OTEL_RESOURCE_ATTRIBUTES` entry always wins. Who sets what:

- **Bare-run** (`dev-up.sh`, `e2e-verify.sh`'s own boot): builds with `GIT_SHA=$(release_revision)`
  (`scripts/lib/release.sh`: HEAD, plus `-dirty` when tracked files differ); environment `dev`.
- **Images**: every Dockerfile takes `ARG GIT_SHA` / `ARG VERSION` and sets the OCI labels
  `org.opencontainers.image.revision`, `.version`, `.source`. `scripts/build-images.sh [name …]`,
  `scripts/launch.sh` (compose `x-release-args`) and CI pass them. Check one with
  `docker inspect --format '{{json .Config.Labels}}' 3commerce/catalog:local`.
- **Compose**: `deploy/.env.dev` → `dev`; `launch.sh --env prod` writes `prod`. **Helm**: `deploymentEnvironment`
  (`values-dev` dev, `values-prod` prod; a release-candidate install uses `--set deploymentEnvironment=test`).
  **CI**: `ci` for every process a job starts.

Each process also logs one `Release identity: service.name=… service.version=… vcs.ref.head.revision=…
deployment.environment.name=…` line at startup (`.run/<svc>.log`; e2e-verify L2b checks it). In Grafana, the
**Services (RED)** dashboard's *Running releases by service* table lists each service's version, commit and
environment; every metric carries `service_version` / `vcs_ref_head_revision` / `deployment_environment_name`
labels, so any RED panel can be split by release. Every Mimir dashboard also draws a purple **Deploy** marker
when a new `service.version` starts reporting (ADR-0069: an annotation query, nothing to post at deploy time), and the
**SLOs** dashboard shows 30-day availability, error budget, burn rate and p95 against the ADR-0029 targets. Admin, Supplier Portal and the storefront have no OTel pipeline
yet (audit P1-2/P1-4); their images carry the OCI labels.

## Bare-run dev (ADR-0009)

The fast inner loop is unchanged — see [Getting started](./getting-started.md):

1. `bash -c 'source scripts/lib/infra.sh && infra_up'` — the whole all-or-nothing infra set (Postgres 18, RabbitMQ 4, Valkey, Kafka, pgAdmin, GlitchTip, LGTM, Pyroscope); never start single infra containers by hand.
2. `dotnet ef database update` per service — migrations.
3. `scripts/run-all.sh start` — gateway + 13 DB-owning services + Notifications worker (bare `dotnet run`).
4. Storefront `pnpm build && GATEWAY_URL=http://localhost:8080 pnpm start` (`:3000`).
5. Admin `dotnet run --project src/Admin` (`:5200`).

## PostgreSQL index-audit workflow (ADR-0033)

Index changes are evidence-first. Before adding a partial, expression, composite, GIN/GiST, or trigram index, capture `EXPLAIN (ANALYZE, BUFFERS)` evidence against seeded or representative data:

```bash
scripts/dev-up.sh --with-frontends --data dummy
scripts/postgres-index-audit.sh --list
scripts/postgres-index-audit.sh catalog-search
scripts/postgres-index-audit.sh > /tmp/3commerce-index-audit.txt
```

Each proposed index should cite the endpoint/query path, row counts, before plan, proposed DDL, after plan, and write-path impact. Index migrations stay inside the owning service and its named schema; no cross-service database reads are introduced.

## Configuration & secrets

Dev defaults below; production values are launch-gated or injected per env.

### Storefront

| Key | Where | Default | Purpose |
|-----|-------|---------|---------|
| `GATEWAY_URL` | env (`src/Storefront/.env.example`; compose sets `http://gateway:8080`) | `http://localhost:8080` | The only origin the storefront talks to. |
| image `remotePatterns` | `next.config.ts` | `picsum.photos` | Dev product images from the seed importer; real CDNs added later. |

### Admin

| Key | Where | Default | Purpose |
|-----|-------|---------|---------|
| `Gateway:BaseUrl` | `appsettings.json` / `appsettings.Container.json` | `http://localhost:8080` / `http://gateway:8080` | Gateway origin. |
| `Admin:AllowedIPs` | `appsettings.json` | `""` (allow all) | Comma-separated IPs/CIDRs; empty = no restriction (dev). |
| `InternalAuth:PublicKey` | `appsettings.json` (dev) / env or Secret (prod) | dev key (committed) | Verifies internal signed claims. The **BL-11 gate** refuses the committed dev key outside `Development`. |
| `MessageBus:ManagementUrl` | code fallback / `appsettings.Container.json` | `http://localhost:15672` / `http://rabbitmq:15672` | RabbitMQ management API for Mission Control bus stats (read-only). |
| `MessageBus:ManagementUser` / `ManagementPassword` | code fallback (dev) / env (prod) | `guest`/`guest` | Management API credentials — rotate outside dev (`docs/ops/secrets.md`). |
| `Observability:GrafanaUrl` | code fallback | `http://localhost:3001` | Mission Control's Grafana link (browser-facing, so localhost is right even containerized). |

The seeded dev admin is `admin@3commerce.local` / `dev-admin-password-1` (Development only).

### Backend config seams (dev defaults)

| Key | Read by | Default | Notes |
|-----|---------|---------|-------|
| `ConnectionStrings:Database` / `RabbitMq` | every service | `localhost` (bare) / `postgres`,`rabbitmq` (container) | Overridden by `appsettings.Container.json` when `USE_CONTAINER_CONFIG=true` (all 13 DB-owning services ship one). |
| `ConnectionStrings:Redis` | gateway, Payments, Identity | unset (Redis-less no-op) | Valkey/Redis fast-path (ADR-0044). Unset ⇒ features fall back to Postgres/in-process. |
| `RateLimiting:Backend` / `OnRedisOutage` | gateway | `InMemory` / `FailOpen` | `Redis` = shared limit across replicas; outage toggle fail-open vs fail-closed (429). |
| `RateLimiting:AuthPermitLimit` / `AnyPermitLimit` | gateway | `30` / `1000` per minute | Per-`{tenant}:{storefront}:{IP}` partition (ADR-0044). `Auth` covers login/register/password-reset — a credential-stuffing guard sized for real many-IP traffic; **prod keeps 30/min** (no appsettings override). `run-all.sh` raises `RateLimiting__AuthPermitLimit` for the **bare-run dev/E2E** stack only, where the whole suite + seed share one IP / the no-tenant partition and would otherwise 429 themselves. |
| `Sessions:Cache:Enabled` | Identity | `false` | Session introspection cache; enable only after a security review. |
| `Store:Currency` | `SampleDataImporter`, Catalog admin defaults, cart fallback (BL-9) | `EUR` | Default store currency; tenant per-currency product pricing rides the data model (#40). |
| `Importer:TargetRows` | `SampleDataImporter` (Catalog) | `10_500` | Sample-import row count. CI sets `400` to keep the projection storm light. |
| `Payments:Mode` | Payments (ADR-0039) | `LocalMock` in Development, `Production` otherwise | Host mode ceiling: `LocalMock` \| `Sandbox` \| `Production`. `PaymentModeGuard` refuses `LocalMock` outside Development at boot. |
| `Payments:DefaultProvider` | Payments | `stripe` | Provider used when an account doesn't name one (`mock`/`stripe`/`polar`/`paypal`/`afterpay`). |
| `Notifications:Email:AllowLoggingSender` | Notifications worker (`EmailSenderGuard`) | `false` | The worker's only sender logs instead of delivering. Outside `Development` it **refuses to boot** unless this is `true` (sandbox acknowledged; compose prod: `NOTIFICATIONS_ALLOW_LOGGING_SENDER=true`, Helm: `notifications.allowLoggingEmailSender`). Only `Development` logs full emails (links included); everywhere else logs subject, reference and a recipient hash only. |
| `Payments:AllowMockEmail` / `Payments:MockEmailTo` | Payments + Notifications worker | `true` / `dev-payments@localhost` (Development only) | TEST-ONLY mock-payment payload email; refused at boot outside Development. |
| `Stripe:SecretKey` (+ `Polar:*`, `PayPal:*`, `Afterpay:*`) | Payments provider adapters | _unset_ | Env-injected per deploy; test/live key prefix is asserted against the mode (`docs/ops/secrets.md`). |
| `Payments:WebhookBaseUrl` | Payments | `http://localhost:8080` | Public base URL used when a payment account is activated: the provider webhook endpoint is (re)registered at `{base}/webhooks/{provider}` and its signing secret rotated in. Set to the real public gateway URL per environment. |
| `Mfa:PlatformMinimum` | Identity | `0` (none) | Platform-wide MFA floor for operator accounts. |
| `Publishing:PreviewSecret` | Marketing | `dev-preview-secret` (code fallback) | Signs publishing preview links — rotate outside dev. |
| `Scheduling:Enabled` | Payments, Usage, Marketing | `true` | Quartz schedulers + the Scheduled-Job Manager control surface (`/admin/jobs/*`). Jobs: `daily-journal` (Payments), `ledger-trial-balance` (Payments, every 5 min — the ledger imbalance metric, ADR-0089), `subscription-auto-renew` (Payments, every 15 min — renews due subs per storefront at that storefront's configured daily time, default 12:00:00, set via `PUT /api/payments/admin/billing-schedules/{storefrontId}`), `usage-charge-retry` (Payments, hourly — dunning retries of declined usage charges, days 1/3/7), `usage-period-close` (Usage — daily period close + prepaid auto-load safety-net sweep), `scheduled-publish` (Marketing). Operators can run-now / pause / edit each job's cron from Mission Control (overrides persist). Integration tests turn it off. |
| `Quartz:MisfirePolicy` | Any Quartz-scheduled service | `DoNothing` | How a trigger recovers after a missed fire time (e.g. downtime): `DoNothing` (skip to the next scheduled fire) or `FireAndProceed` (run once immediately, then resume). |
| `Quartz:MaxJobRetries` | Any Quartz-scheduled service | `0` | In-process bounded retries for a failing job before the run is recorded failed. `0` = no retry (fail on first error). |
| `Quartz:RetryDelaySeconds` | Any Quartz-scheduled service | `5` | Delay between bounded retries. |
| `Marketing:AllowedHosts` | Marketing short links | `localhost` | Comma-separated redirect-host allowlist. |
| `Shipping:QuoteTtlMinutes` | Fulfillment | `30` | Shipping-quote validity window. |
| `Tax:FlatRate` | Payments | `0.19` | Flat-rate fallback; storefront-configured checkout tax is projected into Ordering (#41). |
| `Storefront:BaseUrl` | Notifications worker | `http://localhost:3000` | Base URL for links in outbound email (public URL, not container wiring). |
| Xero client | Payments `Program.cs` | `LoggingXeroClient` | Real OAuth2 Xero is a future swap (ADR-0017). |

## Still deferred — launch gates (PRD Appendix B)

Engineering-complete; these are **business/operational**, not code:

1. **Company registration** — blocks live **Stripe** keys, a real **Xero** org, a real
   `ITaxStrategy` (tax presence), payout currency, and privacy policy/imprint.
2. **Supplier contract** — blocks the real catalog feed and the dropship-vs-warehouse
   decision (modelled today by per-offer/per-line supply and fulfilment types).
3. **External security review** — see `docs/security/asvs-l1-audit.md`.
4. **Real cloud cluster** — the Helm chart is `kind`/CI-proven; a managed k8s target, plus
   prod DB/RabbitMQ credential rotation and a secrets store, are the next rung (ADR-0021).

Until cleared, the platform runs on the keyless dev stack (`FakePaymentProvider` +
`LoggingXeroClient`); the swap to live rails is configuration, not new application code.
Use [Selling information](./selling-information.md) for the approved strategic wording, pros/cons, and compliance-sensitive claim boundaries when presenting the platform externally.
