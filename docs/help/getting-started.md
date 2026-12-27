# Getting started — running the full stack locally

This brings up the entire 3commerce stack on one machine: infrastructure →
database migrations → backend services + gateway + worker → storefront → admin → supplier portal.
There is **no live Stripe or Xero** in dev; payments use a fake provider and Xero
uses a logging client. If you are demoing the stack to a buyer, supplier, or technical
evaluator, pair this runbook with [Selling information](./selling-information.md) so
fake/sandbox rails and launch gates are described accurately.

## Prerequisites

| Requirement | Notes |
|-------------|-------|
| **Container runtime** | Docker or **colima** (`colima start`). Needed for Postgres + RabbitMQ, and for Testcontainers-based integration tests. **VM size: 10 GiB / 4 CPUs** (`colima stop && colima start --cpu 4 --memory 10`; 6 GiB let Loki get OOM-killed and fails the image-build preflight — measured 2026-12-01). The bare-run stack itself peaked at 3903–4479 MB (ADR-0067/0068). Local Postgres allows 300 connections. Container image builds need more (below). |
| **.NET 10 SDK** | Installed user-locally at `~/.dotnet` (no sudo). `DOTNET_ROOT=$HOME/.dotnet`; ensure `~/.dotnet` and `~/.dotnet/tools` are on `PATH`. `.envrc` (direnv) sets this for you — run `direnv allow` after editing it. |
| **Node.js** | For the Next.js storefront and Playwright. CI and the storefront image use Node 26 (LTS). |
| **pnpm** | The storefront's package manager (ADR-0070), at the version `src/Storefront/package.json` `packageManager` pins: `npm install -g pnpm@<that version>` (or `corepack enable pnpm` where corepack ships). `dev-up.sh --with-frontends` stops with this hint when it is missing and runs `pnpm install --frozen-lockfile` when `node_modules` is absent. |
| **dotnet-ef tool** | For applying migrations: `dotnet tool install --global dotnet-ef`. |

### Ports used

| Component | Port |
|-----------|------|
| Gateway (YARP, public origin) | `8080` |
| Backend services | `5101`–`5113` (Identity, Catalog, Ordering, Payments, Fulfillment, Support, Entity, Marketing, Pricing, Audit, Workflow, Entitlement, Usage) |
| Storefront (Next.js) | `3000` |
| Admin (Blazor Server) | `5200` |
| Supplier Portal (Blazor Server) | `5300` |
| Postgres | `5432` |
| RabbitMQ AMQP / management UI | `5672` / `15672` (`guest/guest` in Development only; deployed environments use a generated broker account — `docs/ops/secrets.md`) |
| GlitchTip error inbox (ADR-0067) | `8000` (sign-in: `deploy/observability/glitchtip/glitchtip.env`) |
| Pyroscope continuous profiling (ADR-0068) | `4040` (also Grafana → Explore → Pyroscope) |
| Valkey (Redis-compatible cache) | `6379` |
| Kafka (host listener) / Kafka UI | `29092` / `8090` |
| pgAdmin (all service DBs) | `5480` (admin@3commerce.dev / pgadmin_dev) |
| Grafana (LGTM; admin/admin) | `3001` |
| OTel collector OTLP gRPC / HTTP · Faro receiver | `4317` / `4318` · `8027` |
| Loki / Tempo / Mimir | `3100` / `3200` / `9009` |

> The dev "complete test payment" path and `e2e-verify.sh` address Payments
> directly on **`:5104`** (`/dev/simulate-payment/...`); everything else goes
> through the gateway.

## Step-by-step

### 1. Start infrastructure (the whole infra set — all-or-nothing)

> **Quick start (bare-run, recommended).** One command brings up infra + migrations + every
> service + the frontends, reusing the already-built solution — it never builds container images,
> so it can't OOM a small Docker VM:
>
> ```bash
> scripts/dev-up.sh --with-frontends --seed             # catalog only; stop with: scripts/dev-down.sh
> scripts/dev-up.sh --with-frontends --data smoke       # fast deterministic fixture manifest
> scripts/dev-up.sh --with-frontends --dummy-data       # broad demo data (--data full)
> ```
>
> The manual steps below are the same thing, broken out. For the **containerized** stack, build images
> with `scripts/build-images.sh` (bounded concurrency + memory preflight) — a plain
> `docker compose up --build` builds all 18 .NET images in parallel and will OOM a small (6 GiB) Colima.

```bash
colima start                                                # if using colima
bash -c 'source scripts/lib/infra.sh && infra_up'           # the infra step of dev-up.sh, on its own
```

This starts the **whole infra set** defined in `scripts/lib/infra.sh`: every service of
`docker-compose.infra.yml` under the `portals` profile (Postgres 18, RabbitMQ 4, Valkey, redis-exporter,
Kafka, Kafka UI, pgAdmin, the GlitchTip error inbox :8000 — ADR-0067) plus the observability services bare-run borrows from `docker-compose.yml`
(OTel collector — OTLP :4317/:4318, Faro browser-RUM receiver :8027, health :13133 — Prometheus, Grafana with the provisioned alert rules, Loki, Tempo, Mimir; ADR-0065; and Pyroscope :4040 for continuous profiling, ADR-0068). It waits on every healthcheck and readiness probe
and fails, naming the container, if any member is not ready in time. On first run,
`infra/postgres/init-databases.sql` creates the **service databases**, roles, and extensions (FTS + `pg_trgm`).

> **The infra is all-or-nothing.** Up means every member running and healthy; down means none left at all.
> Never start or stop single infra containers by hand (`docker compose … up -d postgres rabbitmq`,
> `docker stop …`): a hand-started Postgres + RabbitMQ passes every port check while Kafka, pgAdmin and the
> whole telemetry pipeline are missing. `scripts/doctor.sh` reports the infra as `up` / `down` /
> `PARTIAL (missing: …)` and exits 1 on PARTIAL; `scripts/dev-up.sh` heals a partial infra to full, and
> `scripts/dev-down.sh` clears it completely.

### 2. Apply database migrations (once, and after schema changes)

```bash
for s in Identity Catalog Ordering Payments Fulfillment Support Entity Marketing Pricing Audit Workflow Entitlement Usage; do
  dotnet ef database update -p src/Services/$s/Infrastructure -s src/Services/$s/Api
done
```

### 3. Build, then start the gateway + 13 services + Notifications worker

```bash
dotnet build 3commerce.sln
scripts/run-all.sh start          # starts gateway, 13 services, notifications worker
```

`scripts/run-all.sh` runs each app via bare `dotnet run --no-build` in the
background (ADR-0009). Logs land in `.run/<name>.log`, PIDs in `.run/<name>.pid`.
Stop everything with:

```bash
scripts/run-all.sh stop
```

Check readiness (each service exposes `/health/ready`, **internal only** — not via
the gateway):

```bash
for p in {5101..5113}; do curl -fsS localhost:$p/health/ready; done
```

A service binds its port only once its MassTransit bus is up (queues declared and bound), so "connection
refused" (`000`) right after start means it is still waiting for RabbitMQ. It waits up to
`Messaging:StartTimeoutSeconds` (120 s), then exits with `Broker unreachable` in its log — start RabbitMQ
and run the service again.

#### Continuous profiling (ADR-0068) — Linux only

Pyroscope (`:4040`, in the infra set) stores CPU, allocation, lock and exception profiles; Grafana links a slow span
in Tempo to the profile of that very request. The .NET profiler is a **native CLR profiler for Linux only**: every
.NET image carries it (inert until the deployment sets `CORECLR_ENABLE_PROFILING=1` + `LD_PRELOAD` +
`PYROSCOPE_PROFILING_ENABLED=true`; Helm `profiling.enabled`), but the bare-run services on macOS are **never
profiled** — locally Pyroscope holds only its own profiles. To profile a service locally, run its container image with
those variables (runbook "Profiling (Pyroscope)").

### 4. Start the storefront (`:3000`)

Dev mode (hot reload):

```bash
cd src/Storefront
pnpm install --frozen-lockfile    # first time only (and after a lockfile change)
pnpm dev                          # next dev -p 3000
```

Or production mode (what the live smoke tests use):

```bash
cd src/Storefront
pnpm build
GATEWAY_URL=http://localhost:8080 pnpm start
```

The storefront reads `GATEWAY_URL` (default `http://localhost:8080`) — see
`src/Storefront/.env.example`. It talks **only** to the gateway.

#### Storefront telemetry (ADR-0066)

| Variable | Default | What it does |
|---|---|---|
| `OTEL_EXPORTER_OTLP_ENDPOINT` | unset (no export) | SSR spans over OTLP **http/protobuf** — use the collector's `http://localhost:4318` (not the gRPC `:4317` the .NET services use). `dev-up.sh` sets it (`STOREFRONT_OTLP_ENDPOINT=` opts out). |
| `FARO_RECEIVER_URL` | `http://localhost:8027/` (compose/k8s `http://otel-collector:8027/`) | Where the same-origin `/rum` relay forwards browser RUM (the collector's internal `faro` receiver). Missing receiver = batches dropped silently, the page is unaffected. |
| `FARO_ENABLED` | `true` | `false` turns browser RUM off. |
| `PUBLIC_GATEWAY_URL` | unset | Comma-separated browser-facing origins that may receive `traceparent` besides the storefront's own. |
| `OTEL_RESOURCE_ATTRIBUTES` | — | `deployment.environment.name=dev\|test\|prod\|ci`; a production server with none counts as `prod`, which also turns the `/probe/*` error probes off. |
| `SENTRY_DSN` | unset (off) | The GlitchTip `storefront` project DSN (server-only): `/rum` forwards each Faro exception there and SSR errors are sent from `onRequestError` (ADR-0067). `dev-up.sh`/`e2e-verify.sh` set the dev one (`STOREFRONT_SENTRY_DSN=` opts out). |
| `CLIENT_IP_SIGNING_KEY` | unset (unsigned) | The key the storefront signs each shopper's address with for the gateway's rate limiter (ADR-0081); must equal the gateway's `ClientIp:SigningKey`. `dev-up.sh`/`e2e-verify.sh`/`launch.sh` set the dev one (`scripts/lib/client-ip.sh`). Unset = every shopper shares the storefront server's auth window. |
| `TRUSTED_PROXY_HOPS` | `0` | Reverse proxies in front of the storefront that append `X-Forwarded-For`; the shopper is the entry this many from the right. `0` (dev, directly exposed) believes a client-sent header — production sets the real count. |
| `COOKIE_SECURE` | unset (= Secure in a production build) | Every storefront cookie is `Secure` under `next start`/standalone and not under `next dev` (ADR-0082). Browsers accept Secure cookies on `http://localhost`, so local production builds work. `false` only for a deliberately plain-http deployment on a non-local host (the .NET twin is `Cookies:Secure`). |

**Browser security policy (ADR-0082).** The storefront sends a per-request nonce CSP plus nosniff, `Referrer-Policy`,
`X-Frame-Options: DENY`, `Permissions-Policy` and — from a production build reached over https — HSTS
(`lib/security-headers.ts`). Adding a third-party script, frame, font host or browser API call means adding its
origin there (and to ADR-0082), or the browser refuses it and `e2e/security-headers.spec.ts` goes red.

Browser telemetry is anonymous by design (owner decision 2026-11-15): no session or user ids, no IP, no replay,
query strings and tokens scrubbed in the browser **and** in `/rum`. Error pages show a **support reference** (the
server digest or the SSR trace id); find it in `.run/storefront.log` (`"msg":"storefront request error"`, with the
`traceId`) or in Grafana.
The same errors land in the **GlitchTip error inbox** (http://localhost:8000, project `storefront`) tagged with the
release, the trace id and `support_ref` = that reference; .NET errors land in project `backend` (every service,
gateway, worker, Admin and Supplier Portal gets `SENTRY_DSN` from `run-all.sh`/`dev-up.sh`; `SENTRY_DSN=` opts out).

**Source maps.** `pnpm build` builds browser source maps and its `postbuild` step moves them to
`<distDir>/sourcemaps/` (never served; the image only copies `static/`). To symbolicate Faro stack traces, upload
that folder as a build step — e.g. Grafana Cloud: `pnpm dlx @grafana/faro-cli upload --endpoint <url> --app-id <id>
--api-key $FARO_API_KEY --bundle-id <service.version> .next/sourcemaps` — or keep it as a CI artifact and resolve
frames locally (`pnpm dlx source-map-cli resolve <file>.map <line> <col>`). Never copy it into `public/` or `static/`.

### 5. Start the admin console (`:5200`)

```bash
ASPNETCORE_URLS="http://localhost:5200" dotnet run --project src/Admin
```

(The live verification script runs the built DLL directly with
`ASPNETCORE_ENVIRONMENT=Development` to bind `:5200`.) The admin reads
`Gateway:BaseUrl` (default `http://localhost:8080`).

### 6. Start the supplier portal (`:5300`, optional)

```bash
ASPNETCORE_URLS="http://localhost:5300" dotnet run --project src/SupplierPortal
```

The supplier portal also reads `Gateway:BaseUrl` and stays gateway-only.

### 7. Log in and seed the catalog

The dev admin account is seeded:

- **Email:** `admin@3commerce.local`
- **Password:** `dev-admin-password-1`

The catalog starts empty. Log into the admin at `http://localhost:5200`, open
**Imports**, and click **Run sample importer** to load ~10,500 sample SKUs
(see [Admin operations](./admin-operations.md)). After import, the storefront's
home/search pages will show products.

> **Payments in dev run in mock mode.** With no provider credentials, Payments
> defaults to `LocalMock` (`appsettings.Development.json`): checkouts complete
> the full saga and ledger without any external call, and each one emits a
> **TEST ONLY / MOCK PAYMENT** email (with a redacted payload) to the
> Notifications worker log (`.run/notifications.log`). See
> [Testing → payment modes](./testing.md) to point it at your inbox or move to
> sandbox credentials.
>
> **Emails are logged in Development only.** With no email provider, the
> Notifications worker writes every email — including verification and
> password-reset links — to `.run/notifications.log`, which is how local flows
> (and `scripts/e2e-verify.sh --live`) read those links. Those links are bearer
> secrets, so any other environment logs only the subject, reference and a
> recipient hash, and refuses to boot at all unless
> `Notifications:Email:AllowLoggingSender=true` acknowledges a sandbox.
>
> **Operator MFA** is available on the admin **Security** page (`/security`):
> enroll a TOTP factor, manage recovery codes, and set the tenant MFA policy —
> see [Roles &amp; permissions](./roles-permissions.md).

## One-command equivalent

`scripts/dev-up.sh --with-frontends --seed` does steps 1–7 in one go (add `--fresh` to start from an empty
database, `--data full` for the broad demo data). Its infra step brings the whole set up (healing a partial
one: missing or stopped members start, unhealthy ones restart, running ones are left alone) and exits **1**
naming any container that is not running and healthy. It is idempotent — on a fully-up infra it changes
nothing. It waits (bounded) for every service's `/health/ready` before seeding, and prints **`Up.`** only
once every surface is genuinely **ready** — every service, gateway, RabbitMQ, pgAdmin, Kafka UI (cluster
*online*), Grafana, Loki, Tempo, Mimir and the frontends — because several keep warming up well after their containers start. Anything still not ready
after its time budget is named, and the script exits **3** so a chained test run does not start on a
half-ready stack. It also starts the storefront from a clean `.next/`, since the process it replaces may
have died mid-compile. Its build is stamped with HEAD's SHA (`-dirty` when tracked files are uncommitted) and
it prints `release: <version>+<sha>`: every service tags its telemetry with that commit and
`deployment.environment.name=dev`, and logs a `Release identity:` line at startup (ADR-0064, see
[Deployment](deployment.md#release-identity-on-telemetry-adr-0064)). The Admin and Supplier Portal it starts export
OTLP too (service names `admin` / `supplier-portal`), and Grafana carries three .NET dashboards next to the RED
one: *.NET runtime* (GC, heap, thread pool, exceptions), *Messaging* (MassTransit consume/fault/retry rates,
RabbitMQ `_error` depth and redeliveries) and *Database (Npgsql) + N+1* (DB command rate/latency/pool, and Tempo
tables of traces with many or repeated DB commands).

`scripts/e2e-verify.sh --live` then runs the live smoke flows — against that running stack as-is, or, on a
clean machine, against one it boots and tears down itself. It leaves the machine exactly as it found it: an
infra that was up stays up; one it had to bring up (the full set, as dev-up does) is taken fully down again;
a PARTIAL infra is refused. See [Testing](./testing.md).

## Or: containerized launch

The steps above are the **bare-run** dev loop (ADR-0009). To run the whole stack in
containers instead — as a repeatable, deployable launch — use:

```bash
scripts/launch.sh --fresh --env dev     # brand-new deployment (build + up)
scripts/launch.sh --reuse --env dev     # relaunch, keep data
```

Data choices for bare-run dev:

- no flag / `--data empty` — leave databases as they are after migrations.
- `--seed` / `--data catalog` — current behavior: trigger the Catalog sample importer (incremental, so a re-import of an unchanged catalog takes seconds; retried with a back-off, and dev-up exits 5 with `!! catalog import FAILED` if it never lands — ADR-0087), then re-publish every product's sale status + publications to Ordering (`POST /api/catalog/admin/products/republish-facts`, ADR-0079 — idempotent; it lets a database that predates those facts keep selling).
- `--data smoke` — run `scripts/dev-dummy-data.sh --profile smoke` for the fast deterministic fixture manifest used by Playwright.
- `--dummy-data` / `--data dummy` / `--data full` — run `scripts/dev-dummy-data.sh --profile full`, which uses gateway APIs to create broad demo data, scenario products/offers, and representative historical flows where public/admin APIs exist. Every seeded order is a real, sellable checkout on one of the seed's live demo storefronts; a checkout (or other required step) that still fails is printed with its response body, and `dev-up.sh` finishes bringing the stack up and then exits **4**.
- `--data exhaustive` — run the slower state-rich hook for local/nightly validation as it grows.
- `--data mirror-prod` — reserved for a future sanitized production mirror; it intentionally fails today rather than pulling production data.

This brings up all 18 app images + Postgres + RabbitMQ via `docker-compose.yml`, applies
migrations with an EF-bundle migrator, and exposes the same ports (gateway `:8080`,
storefront `:3000`, admin `:5200`, supplier portal `:5300`). The catalog comes up empty — seed it via the admin
Imports screen. Full details (fresh/reuse, dev/prod, Helm/k8s) are in
[Deployment](./deployment.md).

## Backup and restore

`scripts/db-backup.sh` dumps every service database (plus roles) into `backups/<timestamp>/` with checksums; `scripts/db-restore.sh <dir>` restores into a stopped stack, keeping per-service ownership and RLS. Both work against the bare-run infra container. Full procedure, RPO/RTO and the restore drill: [runbook](../runbooks/backup-restore.md).

## Teardown

```bash
scripts/dev-down.sh            # stop services, frontends and infra — keeps all data
scripts/dev-down.sh --clean    # also drops the dev data volumes (what dev-up.sh --fresh does first)
```

It stops processes by recorded pid and by port, never with a `pkill -f` pattern (a pattern also kills
processes this stack did not start). Then it removes **every** infra container — all profiles, leftovers of
the optional PgBouncer/Kafka overlays, the borrowed observability services, stopped/exited ones, and
hand-made containers squatting an infra container name — and verifies none remain, exiting **1** and naming
any survivor. Running it twice is harmless. The data volumes are kept (never `docker volume prune` — it
takes the dev DB with it).

**Unused volumes are cleaned up automatically.** The containerised stack (`scripts/launch.sh`) keeps its own
state in compose project `3commerce` — e.g. `3commerce_rabbitmq_data` — which bare-run dev never mounts, so
after switching back to bare-run Docker shows it as *unused* indefinitely. `dev-down.sh --clean` (and so
`dev-up.sh --fresh`) removes such volumes; a plain `dev-up.sh` / `dev-down.sh` only names them, because
`launch.sh --reuse` would want them back. Never touched: the telemetry volumes bare-run dev borrows from that
project (Loki/Tempo/Mimir/Prometheus) and `launch.sh`'s external Postgres (`3commerce-db_dbdata`). Rules live
in `scripts/lib/volumes.sh`.

Postgres no longer leaves **anonymous volumes** (64-character names, ~8 KB, holding only an empty `data`
folder) behind. The `postgres:18` image declares `VOLUME /var/lib/postgresql`; the named volume used to be
mounted one level lower, so Docker added an anonymous volume on every container create and each plain
down→up orphaned one. It is now mounted at the declared path with `PGDATA=/var/lib/postgresql/pgdata` — the
same `pgdata/` folder inside the volume, so existing data carries over untouched.
