# AGENTS.md

This file provides guidance to AI Agents when working with code in this repository.

## Project Overview

**3commerce** is a from-scratch multi-tenant e-commerce platform for physical goods sourced from large third-party catalogs, built as C# microservices (Identity, Catalog, Entity, Ordering, Payments, Fulfillment, Support, plus the extracted Marketing, Pricing, Audit, Workflow, Entitlement, and Usage services — ADR-0030) communicating async-first over RabbitMQ via MassTransit, each owning its own PostgreSQL database. A YARP gateway is the single public origin; the storefront is Next.js (SSR), admin is Blazor Server. Money flows through a custom double-entry ledger (source of truth) with provider adapters behind a keyed registry (ADR-0039; Stripe sandbox-ready, mock for keyless dev) and nightly journal sync to Xero. The project is deliberately dual-purpose: a launchable real business **and** a hands-on distributed-systems learning vehicle — production quality is required, shortcuts are not. Full rationale lives in the PRD decision log (`docs/prd/3commerce/15-appendix.md`).

> **Status:** what is built, what is still deferred, and where open work lives — `.ai-shared/PROJECT_STATE.md` (read on demand). Launch gates: live Stripe/Xero + carrier creds, external pen test, a managed cloud cluster.

---

## Collaboration protocol (always follow)
- Ask clarifying questions when requirements are ambiguous.
- Prefer small, incremental changes over large rewrites.
- Always provide verification steps (tests run, commands, expected output).
- If a task references product scope/UX/requirements: consult PRD (see below) and produce a Working Brief before coding.
- Track execution status in the canonical tracker `.ai-shared/plans/plan_status_executions.md` AS YOU WORK (start → in_progress, finish → done) — see the Rules entry. Don't park status only in todos/TaskCreate, and never spin up a side 'followups'/'notes' doc.
- Long-running subagents in this environment can trip the harness's 600s no-progress stream watchdog and get killed mid-task (observed 4× on one investigation agent). Mitigations that work: (1) every long-running agent maintains a **checkpoint file** in the scratchpad from the very start (diagnosis, evidence, remaining checklist) and updates it after each step — resumes via SendMessage are then lossless; (2) keep individual commands short with explicit timeouts, scope test runs narrowly (`--filter`), and avoid anything that streams silently for >5 minutes; (3) the supervisor resumes a stalled agent with a message pointing at its checkpoint rather than respawning fresh.

---

## Branching & release flow (ADR-0058 — always, no exceptions)

```
feature/* · fix/* · docs/* · chore/* · test/*  ──squash PR──▶  develop  ──fast-forward──▶  test  ──fast-forward + owner's OK──▶  main (production)
```

- **Every change starts on its own branch cut from `develop`** (`git switch -c fix/<name> origin/develop`) — never from `test` or `main`, never committed straight to a stage branch. Name it `feature/…` (or `feat/…`) for features and `fix/…` for defects; `docs/…`, `chore/…`, `test/…` for the rest.
- **Each branch is tested on its own** — locally per the Definition of Done, plus Playwright when it touches UI or a flow — then opened as a PR with **base `develop`** and squash-merged only when `changes`, `build-test`, `integration` **and `browser-e2e`** are green: `scripts/pr-merge-on-green.sh <pr>` (it refuses any other base).
- **`develop → test`** (the release candidate — one release away from production): `scripts/promote.sh test`, only when `develop`'s tip is green on all six gates (+ `compose-smoke`, `kind-deploy`). Before promoting, run the live suite against `develop`: `scripts/e2e-verify.sh --live` — `test` must pass every e2e case, Playwright included. CI's `browser-e2e` uses the **full** infra set (+ Kafka, pgAdmin, LGTM, so the portal/observability specs run) on pushes to `test`/`main` and the fast `core` set on PRs and `develop`. A portal/observability regression therefore first goes red at the `test` push and blocks `test → main`.
- **`test → main`** (production release): **stop and ask the user first, every time** — then `scripts/promote.sh main --user-approved`. Never automatic, never bundled with other work.
- Promotions are **fast-forward pushes of the already-tested commit** — never a merge, squash, rebase or cherry-pick into `test`/`main`, never a PR against `test`/`main`, never a force-push. If a stage can't fast-forward, stop and investigate.
- A red gate on `develop` blocks promotion: fix forward with another branch → PR → `develop`. Hotfixes take the same path.
- **Subagent worktrees clean themselves up**: `scripts/clean-agent-worktrees.sh` runs after every merge (inside `pr-merge-on-green.sh`) and at session start (`.claude/settings.json` hook). It removes a `.claude/worktrees/agent-*` worktree only when it is clean AND its work is provably landed — its branch's PR merged at that exact commit, or it has commits of its own that are all already in `develop` (squash-merged: merging it changes nothing, or GitHub lists its tip in a merged PR), or it has none and has been idle > 24 h — then deletes the leftover local branches. Don't remove worktrees by hand; never `--force` one that has uncommitted work.
- GitHub rulesets enforce most of this (PR-only squash into `develop`; fast-forward-only, fully-green commits into `test`/`main`; no deletion). They can't check ancestry, so the order `develop → test → main` is on you.
- **"load local up"** (or any request to bring the local stack up): first **ask the user which branch** — a specific `feature/…`/`fix/…` branch, `dev` = `develop`, `test` = `test`, or `prod` = `main`. Switch to it only if the working tree is clean (otherwise ask), then `scripts/dev-up.sh --with-frontends --seed`. Never assume the current branch.

---

## Sources of truth (do NOT auto-load PRD)
- Product requirements: ./docs/prd/PRD.md (load only if task depends on requirements)
- Architecture decisions: ./docs/adr/
- API contracts: ./docs/api/

### PRD Loading Rule
Only read PRD sections when the task involves:
- new feature implementation,
- changes to user flows,
- acceptance criteria / scope questions,
- rollout
- telemetry/metrics requirements.

When PRD is needed:
1) Read only the relevant PRD sections.
2) Write a short "Working Brief" in the chat:
   - Goal
   - Non-goals
   - Requirements (FR-#, NFR-#)
   - Acceptance criteria
   - Test/verification plan
3) Implement to the brief and verify via commands below.

---

## Tech Stack

| Technology | Purpose |
|------------|---------|
| .NET 10 (LTS) / C# | All backend services, gateway, admin, supplier portal, worker, CLI |
| ASP.NET Core minimal APIs | One small HTTP surface per service |
| EF Core 10 + Npgsql | Persistence + migrations, one DbContext per service |
| PostgreSQL 18 | One container, **one database + login per service** (ADR-0008), each service's tables in a **named schema** within its DB (`<service>.*`, ADR-0022); FTS + pg_trgm + JSONB for catalog search |
| MassTransit v8 + RabbitMQ | Async events, saga state machines (checkout, refund), EF transactional outbox |
| Kafka (Confluent.Kafka) | Durable event-stream lane beside the RabbitMQ bus — replayable facts, not commands (ADR-0034) — library-ready but **not wired by any service yet** (audit E11) |
| Valkey (Redis-compatible, StackExchange.Redis) | Shared session-introspection cache, distributed rate limiting, idempotency/webhook-dedupe fast path — never a source of truth (ADR-0044) |
| YARP | Gateway: single public origin, session validation, internal claims, rate limiting |
| Next.js (App Router, SSR) + TypeScript + Tailwind | Storefront (SEO at catalog scale, rich UX); package manager **pnpm** pinned by `packageManager`, settings in `pnpm-workspace.yaml` (ADR-0070) |
| Blazor Server | Admin app + SupplierPortal (all-C# internal tooling) |
| Stripe.net (test mode) | v1 payment rail behind `IPaymentProvider`; Payment Element client-side (SAQ-A) |
| Xero (behind `IXeroClient`) | Nightly summary journals + per-refund postings; today the registered client is `LoggingXeroClient` — the real OAuth2 client is a launch-gate swap |
| Argon2id (vetted library) | Password hashing — custom auth flows, never custom crypto |
| OpenTelemetry → self-hosted Grafana LGTM | Traces/metrics/logs via the OTel collector into Loki/Tempo/Mimir + Grafana (alert rules, SLO dashboard, deploy markers) (ADR-0065, 0069); storefront browser RUM with Grafana Faro relayed through the storefront's `/rum` route (ADR-0066) |
| GlitchTip (Sentry SDK) · Pyroscope | Error inbox with release + trace id (ADR-0067) · continuous profiling with span profiles (ADR-0068) |
| xUnit + Testcontainers | Tests against real Postgres/RabbitMQ; MassTransit test harness |

---

## Commands

```bash
# Development — bare-run, ADR-0009 (the light default; never builds images, so it can't OOM the Docker VM)
scripts/dev-up.sh --with-frontends --seed          # ONE command: infra + migrate + all services + frontends + seed;
                                                    # prints "Up." only once every portal is ready (exit 3 + names if not)
scripts/dev-down.sh                                 # stop everything; proves NO infra container is left (exit 1 + names if not)
# The infra is ALL-OR-NOTHING (one definition: scripts/lib/infra.sh — infra compose `portals` + the observability
# services borrowed from docker-compose.yml: OTel collector, Prometheus, Grafana, Loki, Tempo, Mimir, Pyroscope).
# dev-up heals a PARTIAL infra to full (exit 1 naming any member not healthy); never start/stop single infra containers.
# ...or piecemeal:
bash -c 'source scripts/lib/infra.sh && infra_up'  # the WHOLE infra set, health-waited (dev-up's step 1)
dotnet run --project src/Services/<Name>/Api        # per service; same for Gateway, Workers
cd src/Storefront && pnpm dev                        # Next.js storefront (pnpm, ADR-0070: `npm i -g pnpm@<packageManager pin>` once)

# Containerized launch (full stack in containers) — ADR-0021
# Building all 19 images (18 .NET + the storefront) needs a Docker VM with ~8+ GiB RAM. `docker compose up --build` builds them in
# PARALLEL and WILL OOM a small VM (a 6 GiB Colima) and crash the daemon. Use the bounded builder below,
# or use the dev VM size (10 GiB / 4 CPU): `colima stop && colima start --cpu 4 --memory 10`.
scripts/build-images.sh [name …]                    # builds every (or the named) image PARALLEL=2 at a time, with a memory
                                                    # preflight; stamps GIT_SHA/VERSION build args + OCI labels (ADR-0064)
scripts/launch.sh --fresh --env dev                 # brand-new deployment (down -v + build + up)
scripts/launch.sh --reuse --env dev                 # relaunch, keep data
scripts/launch.sh --fresh --env prod                # rotated keys, BL-11 gate enforced

# Build
dotnet build 3commerce.sln
cd src/Storefront && pnpm build

# Lint
dotnet format --verify-no-changes
cd src/Storefront && pnpm lint

# Typecheck
# (C#: covered by build)
cd src/Storefront && pnpm exec tsc --noEmit

# Storefront E2E (Playwright/Chromium; requires the stack running + storefront on :3000)
cd src/Storefront && pnpm test:e2e

# Unit Tests
dotnet test 3commerce.sln

# E2E Integration (Testcontainers spins up Postgres/RabbitMQ; Docker must be running)
dotnet test tests/ --filter Category=Integration

# Full regression check (run after building new features)
scripts/e2e-verify.sh          # automated suites (build, format, unit, integration, storefront, vuln)
scripts/e2e-verify.sh --live   # also runs live user-journey flows: AGAINST the running stack if one is fully up
                               # (no build/migrate/restart/teardown), else it boots its own and stops only that —
                               # incl. the FULL infra set, taken fully down again; a PARTIAL infra is refused

# Git hooks (once per clone): commit-msg rejects AI-authorship trailers; pre-push format-verifies changed projects
git config core.hooksPath .githooks

# Release flow (ADR-0058): merge a feature/defect PR into develop once its gates are green
# (run in the background; never switches your branch), then promote stage by stage
scripts/pr-merge-on-green.sh <pr-number>           # PRs with base develop only
scripts/promote.sh test                             # develop → test (fast-forward, all six gates green)
scripts/promote.sh main --user-approved             # test → main = PRODUCTION — only after the user says yes
scripts/promote.sh test --wait                      # same, but waits for running/queued gates first (WAIT_TIMEOUT_MIN=60,
                                                    # WAIT_INTERVAL=30) — never hand-roll a wait loop; DRY_RUN=1 previews
scripts/clean-agent-worktrees.sh                    # remove finished subagent worktrees + merged local branches (also automatic)
```

---

## Debugging — where things log + one-shot triage

Run the tool first; hand-tail logs only when it points you somewhere.

- `scripts/doctor.sh` — local env in one shot: the infra set as `up` / `down` / `PARTIAL (missing: …)`
  (per container; PARTIAL exits 1), every service's `/health/ready` (manifest-driven), the frontends, and the
  last error lines from `.run/<svc>.log` for anything down.
- `scripts/host-check.sh [--deep] [--logs] [target]` — full sweep of a host (containers, health, **RabbitMQ bus state**, infra logs, observability, compose, resources, Colima OOM log; on `local` also the dev infra `up`/`down`/`PARTIAL` state — PARTIAL exits 1). Runs over local / SSH VPS / GCP (`scripts/lib/hosts.sh`), so the same diagnosis works on Hostinger/EC2/GCE/Azure; `--logs` adds CloudWatch/GCP/Azure managed logs.
- `scripts/ci-logs.sh [branch]` — the latest CI run's **failing jobs + their error lines** (automates
  `gh run view --job <id> --log | strip-ansi | grep <error-signatures> | tail`). Defaults to the current branch.
- `browser-e2e` job log, last step "Runner resources + Playwright tally" (`scripts/ci-resources.sh report`):
  runner size, peak load, lowest available memory, the Playwright tally **including flaky** (CI retries hide
  starved tests), and which portal specs ran or skipped. Read it for a slow or flaky run.

Bare-run + compose-dev logs are **verbose by default** (app `Debug` + EF SQL + MassTransit), so a failure usually carries its own diagnosis — no need to reproduce with more logging. Quieten bare-run with `LOG_LEVEL=Information scripts/run-all.sh start`; compose verbosity is in `deploy/.env.dev`.

Log locations:

| Where | How to read it |
|---|---|
| Bare-run services | `.run/<name>.log` (e.g. `.run/payments.log`) |
| Storefront / admin / supplier portal | `.run/storefront.log` · `.run/admin.log` · `.run/supplier-portal.log` (not `/tmp` — macOS deletes files there after ~3 days untouched) |
| E2E screenshots (every run, never overwritten) | `test-artifacts/screenshots/INDEX.md` — per-case history, pixel-level change flags; `node scripts/screenshots/shots.cjs compare [--diff]` |
| Containerized services | `docker compose logs <service>` |
| CI job | `gh run view --job <id> --log` (or just `scripts/ci-logs.sh`) |
| kind-deploy pod events | inside the **kind-deploy job log** (the "Diagnostics on failure" step) — NOT `docker logs` |

Lesson from the field: **read the failing step's RAW log before tuning.** Cascading symptoms mislead —
kind-deploy's real cause was `no space left on device`, not the probe timeouts it looked like; a
compose-smoke failure was a NuGet **cache-mount race**, not a code bug. Match the fix to the first error.

## Project Structure

```
3commerce/
├── AGENTS.md                      # this file
├── .ai-shared/                    # PROJECT_STATE.md (status) + plans/ (phase plans + plan_status_executions.md tracker)
├── .claude/                       # settings.json (shared deny rules + SessionStart worktree-cleanup hook) + skills/; settings.local.json is git-ignored; worktrees/ = subagent worktrees (not in .gitignore — exclude it via .git/info/exclude)
├── .githooks/                     # commit-msg (no AI trailers) + pre-push (format-verify); enable: git config core.hooksPath .githooks
├── docs/
│   ├── prd/                       # PRD index + section files (do not auto-load)
│   ├── adr/                       # architecture decision records + adr_index.md
│   ├── api/                       # API contract files + api_contracts_index.md
│   ├── help/                      # HTML wiki (index.html) + screenshots promoted by shots.cjs
│   ├── reference/                 # working guidelines: components.md, api.md, engineering-gotchas.md; tax-invoicing-research.md (ADR-0063 jurisdiction research); eu-vat-adviser-brief.md (parked EU VAT questions for the tax adviser)
│   ├── reviews/                   # point-in-time reviews: prd-vs-implementation.md, observability-capability-audit.md (owns the obs_* tracker rows)
│   ├── ops/                       # secrets.md (BL-11 dev secrets, rotation, per-deploy provider credentials) · helm-deploy.md (image tags, external Postgres, PVCs — ADR-0088)
│   ├── security/                  # asvs-l1-audit.md
│   └── runbooks/                  # mvp-walkthrough.md, messaging observability/security runbooks, observability.md (collector/LGTM/alerts, ADR-0065), order-confirmed-backfill.md (ADR-0060 operator tool), backup-restore.md (backup/restore/DR, RPO/RTO, restore drill — ADR-0086), rollback.md (Helm/compose/git rollback, forward-only migrations, new secrets, checklist — ADR-0090)
├── docker-compose.yml             # containerized full stack (ADR-0021, launch.sh): every app image + migrator + RabbitMQ + Kafka/Kafka UI + the observability services bare-run borrows
├── docker-compose.db.yml          # the containerized stack's external Postgres (own lifecycle; launch.sh --fresh resets it)
├── docker-compose.prod.yml        # prod-mode overlay for launch.sh --env prod (rotated ES256 keypair, BL-11)
├── docker-compose.infra.yml       # bare-run infra (ADR-0009): Postgres/RabbitMQ/Valkey core + `portals` profile (Kafka, Kafka UI, pgAdmin, redis-exporter, GlitchTip error inbox :8000 — ADR-0067); ports bound to 127.0.0.1 (audit E6)
├── docker-compose.infra.pgbouncer.yml # Optional PgBouncer overlay for bare-run infra (ADR-0032)
├── docker-compose.infra.kafka.yml # Older standalone Kafka/Kafka UI overlay (`kafka` profile); Kafka now ships in the infra file's `portals` profile (ADR-0034)
├── docker-compose.pgbouncer.yml   # Optional PgBouncer runtime-pooling overlay (ADR-0032)
├── infra/                         # postgres/init-databases.sql (service DBs + roles + extensions) · pgadmin/ (servers.json + pgpass for the dev pgAdmin)
├── deploy/                        # helm/ (3commerce chart + make-secret.sh = emits the Secrets a non-Development render requires (DB passwords, RabbitMQ credentials, postgres-exporter) + observability/ = self-hosted LGTM + GlitchTip + Pyroscope install set, ADR-0065/0067/0068), migrator/ (EF bundles), observability/ (dev collector + LGTM configs, Grafana dashboards + alert rules, glitchtip/ = dev error-inbox entrypoint + bootstrap + DSNs), pgbouncer/
├── scripts/                       # bring-up/diagnostics/regression/dev dummy-data scripts + release flow (pr-merge-on-green.sh, promote.sh) + db-backup.sh / db-restore.sh / backup-drill.sh (ADR-0086; Helm CronJob `backup.enabled` in deploy/helm/3commerce/templates/backup.yaml, chart copy of db-backup.sh in files/ pinned by e2e A9)
│   ├── lib/services.sh            # THE service list (name:path:port) — everything else derives from it
│   ├── lib/infra.sh               # THE local infra set (all-or-nothing): infra_up / infra_down / infra_state — dev-up, dev-down, e2e-verify, doctor, host-check
│   ├── lib/release.sh             # release identity (ADR-0064): release_revision (HEAD SHA + -dirty) / release_version — what builds + images are stamped with
│   ├── lib/glitchtip.sh           # the dev GlitchTip error inbox (ADR-0067): glitchtip_dsn backend|storefront (SENTRY_DSN for bare-run), glitchtip_api
│   ├── lib/hosts.sh · procs.sh · preflight.sh · volumes.sh  # host-check targets · process hygiene (run-all/dev-up/dev-down) · Docker-VM memory preflight · dev/containerized volume keep-set + cleanup
│   ├── lib/net.sh · prod-secrets.sh  # bounded + retried git/gh calls for promote/pr-merge (audit C5) · launch.sh --env prod's saved key set (deploy/.secrets.prod, git-ignored)
│   ├── rotate-secrets.sh          # generates the per-environment secret set for non-Development deploys (BL-11); docs/ops/secrets.md
│   ├── check-alert-rules.sh       # proves the Grafana alert rules provision + evaluate on the running stack (ADR-0065/0089)
│   ├── verify-golive-gate.sh      # live proof of the storefront go-live readiness gate (ADR-0043)
│   ├── postgres-index-audit.sh · seed-monitor-demo.sh · fe-audit.mjs · fe-flow.mjs  # read-only EXPLAIN capture (ADR-0033) · Mission Control demo rows · frontend crawl audit · cross-portal checkout flow check
│   ├── check-test-hygiene.sh      # generated test inventory in e2e-verify's checklist (`--write`) + no unannotated Playwright sleeps (ADR-0106; unit lane TestHygieneTests, e2e A3zz26)
│   ├── tests/release-tooling.sh   # hermetic release-script checks (fake gh + bare origin + slow ssh): promote gate semantics, hang guards, prod key set — e2e-verify A9b + CI build-test
│   ├── lib/client-ip.sh           # the storefront's client-IP signing key (ADR-0081): the committed dev key for dev-up / e2e-verify / launch.sh dev
│   └── screenshots/               # screenshot-history CLI + index builder (shots.cjs, lib.cjs)
├── test-artifacts/screenshots/    # GITIGNORED screenshot history: runs/<runId>/…, INDEX.md, index.json
├── .github/workflows/ci.yml      # jobs: changes, build-test (build/format/unit + release-tooling), integration, browser-e2e (Playwright), docker matrix, compose-smoke, kind-deploy (+ kubeconform of the Helm chart dev/prod values); PR concurrency, contents:read token, job timeouts, SHA-pinned actions (ADR-0058 amendment)
├── .github/dependabot.yml        # (+ pull_request_template.md) weekly grouped bumps: NuGet (no MassTransit majors), storefront pnpm, actions, Dockerfile base images
├── 3commerce.sln                  # every project (68 incl. tests); Directory.Build.props / Directory.Packages.props (CPM)
├── src/
│   ├── BuildingBlocks/
│   │   ├── Contracts/             # message contracts ONLY (versioned additively)
│   │   ├── Infrastructure/        # AddServiceBus (outbox/inbox), AddServiceTelemetry, ProblemDetails, health
│   │   └── Observability/         # LIGHT OTel block (no MassTransit/EF): ReleaseIdentity, AddTelemetryCore, ErrorTracking (GlitchTip, ADR-0067), Profiling (Pyroscope span profiles, ADR-0068), Blazor telemetry (Admin/SupplierPortal), ClientIp/ (signed client IP + trusted X-Forwarded-For, ADR-0081), WebSecurity/ (browser security headers + Secure cookie policy, ADR-0082)
│   ├── Gateway/                   # YARP (port 8080); Dockerfile per runnable project; RateLimiting/ (client IP + per-account windows, ADR-0081); tests/ = 3commerce.Gateway.Tests
│   ├── Services/
│   │   ├── Identity/  ├── Catalog/  ├── Ordering/  ├── Payments/  ├── Fulfillment/  ├── Support/  ├── Entity/
│   │   ├── Marketing/  ├── Pricing/  ├── Audit/  ├── Workflow/  ├── Entitlement/  └── Usage/
│   │   #  each: Api/ Domain/ Infrastructure/ + tests/; ports 5101-5113 (scripts/lib/services.sh)
│   ├── Workers/Notifications/     # email worker (event consumer, not a service) (+ tests/ = 3commerce.Workers.Notifications.Tests: consumers on the harness bus)
│   ├── Storefront/                # Next.js storefront, pnpm (pnpm-lock.yaml + pnpm-workspace.yaml, ADR-0070) (+ e2e/ e2e-admin/ e2e-supplier/ Playwright suites;
│   │                              #   e2e-support/ = capture() + the screenshot-history reporter + fixtures.ts,
│   │                              #   the shared hermetic base `test` every spec imports)
│   ├── Admin/                     # Blazor Server operator console (:5200) (+ tests/ = 3commerce.Admin.Tests: the real host on a fake gateway — sessions, antiforgery, IP allowlist, ADR-0084)
│   ├── SupplierPortal/            # Blazor Server supplier portal (:5300) (+ tests/ = 3commerce.SupplierPortal.Tests, sharing Admin/tests/PortalTestSupport.cs)
│   └── Cli/                       # .NET global-tool CLI (3commerce.Cli): `auth login/logout/whoami` + rbac/entity/… admin commands, gateway-only (ADR-0026) (+ tests/ = 3commerce.Cli.Tests: the built tool against a fake gateway)
├── tools/script-console/          # Python/Tkinter local GUI for scripts + host/service status
├── tools/order-confirmed-backfill/ # .NET operator tool (ADR-0060): re-Send OrderConfirmed / StorefrontDuplicated (`storefront-duplicated` command) to the consumer that missed it; `subscription-quantity` re-prices legacy multi-unit subscriptions (ADR-0057); `payment-customer-email` gives pre-#332 payment vaults their member's email
└── tests/3commerce.IntegrationTests/  # Testcontainers spine tests (outbox, redelivery, idempotency)
```

---

## Architecture

Event-driven microservices cut along business-capability seams. State changes propagate as MassTransit events over RabbitMQ; synchronous REST between services is allowed only for read-time queries, never inside a saga step. Checkout (Ordering) and refund (Support → Payments) are MassTransit saga state machines with timeouts and compensation. Every "write DB + publish event" goes through the EF Core transactional outbox; every consumer is idempotent (dedup by message ID; Stripe webhooks by event ID).

Data: hard isolation — no cross-database joins, no shared domain types. When a service needs another's data for display (e.g. product names on orders), it keeps a local copy updated via events. Each service's tables (domain + the MassTransit outbox/inbox/saga-state) live in a **named schema** within its own database (`<service>.*`, not `public`; ADR-0022). The Payments ledger is append-only double-entry and is the source of truth for all money facts; Stripe is a rail, Xero is a downstream report.

> **Adding a DB-owning service — named-schema rules (ADR-0022):** `modelBuilder.HasDefaultSchema("<svc>")`; pin `MigrationsHistoryTable("__EFMigrationsHistory", "public")` on `UseNpgsql`; set `PostgresLockStatementProvider(enableSchemaCaching: false)` on the EF outbox **and** every saga `EntityFrameworkRepository` (the schema cache leaks across services in the in-process tests otherwise); **schema-qualify all raw SQL** (EF qualifies automatically; raw SQL does not); generate migrations with the schema baked in (`EnsureSchema`), never a `SET SCHEMA` move.

Auth: opaque session token in a Secure/HttpOnly cookie, validated at the gateway against Identity (cached ≤ 60 s), converted to a short-lived signed internal-claims JWT that services verify by signature only. Public traffic reaches services exclusively through the gateway.

Multi-tenancy (platform expansion, landed on `main`): the platform is **strictly multi-tenant** — a tenant is one legal operating business; `Principal`s span tenants; customers are tenant-scoped (email unique per tenant). Tenant-owned rows carry `TenantId` and are isolated by **PostgreSQL RLS** (transaction-scoped `set_config('app.tenant_id', …, true)`, `FORCE ROW LEVEL SECURITY`, non-superuser service role) **plus** application checks. Authorization is a central **PDP in Identity** + service-side **PEP**, with fully dynamic admin-defined **RBAC** over a code-defined permission registry. New surfaces: an **Entity** master-data service, a generic **SupplierPortal**, and an installable **.NET global-tool CLI** (`src/Cli`, Gateway-only). See **ADR-0023** (strict multi-tenancy), **0024** (RLS), **0025** (PDP/PEP + RBAC), **0026** (service accounts + CLI), **0027** (Entity boundary).

> **Composable supply (ADR-0028, Phase 4 mt4_*):** how a product is *sourced/delivered/charged* lives on a first-class **Offer** (product supply profile) `(product/variant × supplier) → supply category + fulfilment type + price + pricing model`, not on the product. One shared `FulfilmentType`/`SupplyCategory`/`BillingMode`/`PricingModel` vocabulary (`BuildingBlocks.Contracts.Supply`) replaces the old per-service enums + the bus string. Fulfillment owns **inventory + reservations + an append-only movement ledger** (single stock owner; Catalog mirrors availability), **carrier integrations** (tenant default + per-storefront override; `CredentialRef` only), **shipping quotes** (`ISupplyStrategy`/`ICarrierRateProvider` seams, Fake keyless + AusPost/DHL sandbox, quote expiry/revalidation/fallback), and **dropship** supplier-order forwarding (`ISupplierOrderProvider`, Fake-first) + a supplier availability feed. Checkout resolves each line's offer from a local `OfferCopy` read model (Catalog `OfferChanged`); `OrderConfirmed` carries tenant + ship-to + per-line supply so Fulfillment consumes warehouse stock and auto-forwards dropship lines. Digital supply (entitlements/usage/subscriptions/pricing) is the Phase-7 axis behind the same seam.

> **Writing tenant-owned tables under FORCE RLS (ADR-0024):** every write/read must run inside a tenant scope — `db.RunInTenantScopeAsync(TenantContext.ForTenant(id), …)` or `BeginTenantScopeAsync` (tenant scope for tenant-keyed ops; **platform scope** for secret-keyed cross-tenant lookups like session introspection). An unscoped `INSERT` fails the `WITH CHECK` policy (`42501`) as the non-superuser service role — and superuser-connected tests will *not* catch it, so validate via the containerized launch / a non-superuser test (see `IdentityUsersRlsTests`). Secret-keyed tables (Identity `Sessions`/`EmailTokens`, looked up by global hash) stay isolated cryptographically, not by RLS.

---

## Rules

The following repository rules must always be followed:

- Maintain project structure updated: everytime a folder/file of significance for the Project is add/updated/removed, maintain Projec Structure section updated.

- Architecture Decision Records: for each architectural decision made create and add a new adr file into `docs/adr/<NNNN-adr-decision-description>.md`, and add its pertinent entry into the ADR Index file `docs/adr/adr_index.md`, if adr index file does not exist then create it.

- API Contracts: add every single API contract files into `docs/api/`, and add its pertinent entry into the API Contracts Index file `docs/api/api_contracts_index.md`, if api contracts index file does not existe then create it.

- Frontend components: when working on front-end components (Storefront or Admin UI), read `docs/reference/components.md` first and follow it.

- API endpoints: when adding or changing API endpoints in any service, read `docs/reference/api.md` first and follow it.

- Service list = ONE source: the canonical list of DB-owning services lives in `scripts/lib/services.sh` (name:path:port). `run-all.sh`, `dev-up.sh`, and `build-images.sh` all read it. When adding/removing a service, edit it there — and also the parallel lists that are NOT yet derived from it: the CI `docker` matrix + kind-deploy `df` map (`.github/workflows/ci.yml`), `deploy/migrator/Dockerfile` bundle loop, and `infra/postgres/init-databases.sql`. `scripts/e2e-verify.sh`'s L1 DB count derives from `init-databases.sql` (copy that pattern).

- Keep these in sync (maintenance triggers — update the right-hand file in the SAME change):

  | When you… | Update |
  |---|---|
  | add/remove a DB-owning service | `scripts/lib/services.sh` (+ the non-derived lists in the rule above) — `doctor.sh`/`host-check.sh`/`dev-up.sh`/`run-all.sh` derive from it automatically |
  | add a deploy target (VPS / cloud VM) | `scripts/lib/hosts.sh` |
  | add infra — a new port, container, log location, or observability endpoint | `scripts/host-check.sh` (the `probe`) + `scripts/doctor.sh` if it's a health surface; a new infra container joins the all-or-nothing set automatically (derived from the compose files by `scripts/lib/infra.sh`) — add a readiness probe in `_infra_probe` if it has no healthcheck, and borrow observability services only via `DEV_BORROWED_SERVICES` there |
  | change a `/health` path or readiness convention | `scripts/doctor.sh` + `scripts/host-check.sh` |
  | a new CI failure keyword matters | `scripts/ci-logs.sh` `SIG` signatures |
  | add/rename a CI job that gates a stage, or change a stage's gates | the GitHub rulesets (`gh api repos/{owner}/{repo}/rulesets`), `REQUIRED` in `scripts/promote.sh` + `scripts/pr-merge-on-green.sh`, and ADR-0058's table |
  | move/rename a Dockerfile or change image naming | `scripts/build-images.sh` `image_name()` + the CI `docker` matrix |
  | change the storefront/admin UI (pages, buttons, flows) | re-run `e2e/screenshots.spec.ts` + `e2e-admin/screenshots.spec.ts` (they archive a new run — they no longer write the wiki), review with `node scripts/screenshots/shots.cjs compare --diff`, then `shots.cjs promote <runId>` → refreshes `docs/help/assets/screenshots/*` for `screens.html` |
  | add/change a service's endpoints | `docs/api/api_contracts_index.md` + `docs/help/services.html` |
  | change `PermissionRegistry` roles/permissions | `docs/help/roles-permissions.html` |
  | change dev bring-up or logging defaults | `docs/help/getting-started.{md,html}` + `scripts/README.md` |

- New DB-owning service checklist (each item has bitten us): (1) `appsettings.json` + `Properties/launchSettings.json` with the service's DB connection, RabbitMq, InternalAuth dev key, and port (bare-run needs them — container config alone is not enough); (2) register the MassTransit outbox in `OnModelCreating` (`AddInboxStateEntity`/`AddOutboxMessageEntity`/`AddOutboxStateEntity`) or the service crash-loops at startup; (3) give each consumer a UNIQUE class name across services (the kebab queue name is derived from it — two `OrderConfirmedConsumer`s share one queue and compete; this shipped once and split every order between Fulfillment and Notifications, ADR-0060) — prefix a consumer of an already-consumed event with its service (`FulfillmentOrderConfirmedConsumer`), never set an explicit endpoint name, and reference the new Api project from `tests/3commerce.IntegrationTests` so `ConsumerEndpointNameTests` (unit lane) covers it — it fails the build on any queue two services share; (4) add it to `scripts/lib/services.sh` + the non-derived lists above; (5) gateway route + cluster in both gateway appsettings; (6) `InitialCreate` migration. See ADR-0030.

- Image builds + memory: never `docker compose up --build` the full stack on a small Docker VM — it builds all 19 images (18 .NET + the storefront) in parallel and OOM-crashes the daemon. Use `scripts/build-images.sh` (bounded concurrency + memory preflight) or bare-run (`scripts/dev-up.sh`). When diagnosing a CI/deploy failure, read the failing step's RAW log first — kind-deploy's real cause was `no space left on device`, not the cascading probe timeouts it looked like.

- Plan status tracker (the single source of execution status): for EVERY task you start or finish, update `.ai-shared/plans/plan_status_executions.md` — a row in the established table (`Task_ID | Task_Name | Phase | Status | Plan Path | Comments`), status `pending`→`in_progress`→`done`, with the execution detail (deviations, GOTCHAs, DEFER notes, PR #) in the **Comments** column, and `Plan Path` pointing at the owning phase plan under `.ai-shared/plans/`. This is canonical: do NOT keep status only in TaskCreate/todos, and do NOT create a separate `*-followups.md` / notes doc — if a canonical file can't hold something, ENHANCE it (richer Comments, a new column, or a phase-plan section), never a side file. Update it in the SAME change as the work, not at the end. The file is large (~530 rows) — **never read it whole**: find open work with `grep -nE '\| (pending|in_progress|blocked) \|'`, and a row with `grep -n '^| <Task_ID> '`, then read or edit just that line. Keep each Comments cell to a few sentences (outcome, PR #, the one GOTCHA that matters); put longer execution detail in the owning phase plan and point to it.

- Screenshots are records, never overwritten or deleted: every E2E screenshot goes through `capture()` (`src/Storefront/e2e-support/screenshots.ts`) — never `page.screenshot({ path })` — so each run lands in its own `test-artifacts/screenshots/runs/<runId>/` folder, paired with its test's outcome, and `INDEX.md` records the history (compare by decoded pixels: `same` / `minor` noise / `changed`). The wiki images (`docs/help/assets/screenshots/`) change ONLY via `node scripts/screenshots/shots.cjs promote <runId>`, which refuses shots from failing tests and records the promotion. Prefer promoting from a `dev-up.sh --fresh` run: long-lived dev databases accumulate E2E leftovers that end up in the images.

- Regression test list: whenever a test is added, removed, or renamed — a unit/integration test (`*Tests.cs`), or a live end-to-end user-journey — update `scripts/e2e-verify.sh` so it stays the complete regression command: add/adjust the matching check **and** its line in the COVERAGE CHECKLIST header comment. Automated tests belong in the `A*` group, live full-stack flows in the `L*` group. Then run `scripts/check-test-hygiene.sh --write`: the checklist ends with a GENERATED inventory of every `*Tests.cs` class and Playwright spec, and the unit lane (`TestHygieneTests`) fails while it is stale (ADR-0106). A new MassTransit consumer needs a test too — `ConsumerTestCoverageGuardTests` fails the build otherwise. The script must continue to pass (`scripts/e2e-verify.sh` and `--live`) after the change.

---

## Code Patterns

### Naming Conventions
- C#: standard .NET conventions (PascalCase types/methods, camelCase locals); projects named `3commerce.<Area>.<Layer>` (e.g. `3commerce.Ordering.Api`).
- Message contracts: past-tense events (`OrderConfirmed`, `ProductUpserted`), imperative commands (`AuthorizePayment`); records in `BuildingBlocks.Contracts`.
- TypeScript (Storefront): Next.js App Router conventions; components PascalCase, route folders kebab-case.

### File Organization
- Each service = `Api/` (endpoints, DI), `Domain/` (entities, invariants — no infrastructure references), `Infrastructure/` (EF, consumers, adapters), plus a test project.
- Shared code is plumbing and contracts only — **never shared domain logic**; duplication between services is preferred over coupling.
- Abstraction seams: `ISupplierImporter`, `ISearchProvider`, `IAuthService`, `IEmailSender` (one v1 implementation each, plus dev/test doubles) and `ITaxStrategy` (one per regime: storefront rate, zero, home regime, EU OSS — ADR-0038/0063); `IPaymentProvider` adapters resolve via the keyed `IPaymentProviderRegistry` (mock/stripe/polar/paypal/afterpay, ADR-0039) — never inject a provider directly. Do not add new speculative interfaces.

### Messaging endpoint naming (ADR-0060)
- Queue name = kebab-case of the consumer/saga type name, unprefixed, one shared vhost (`MassTransitExtensions.EndpointNameFormatter` — the only formatter; buses are built only by `AddServiceBus`). So a consumer class name must be unique across ALL services: two services with the same name become competing consumers and each message reaches only one. Name a consumer of a shared event for its service (`FulfillmentOrderConfirmedConsumer`, `EntitlementIssuingConsumer`). Enforced by `ConsumerEndpointNameTests` (unit lane, e2e-verify A3d) and live by L17b.

### Bus startup (ADR-0061)
- A service binds its port only once its bus is up: `AddServiceBus` sets `MassTransitHostOptions.WaitUntilStarted`, bounded by `Messaging:StartTimeoutSeconds` (default 120 s) — after that the start throws `Broker unreachable` and the process exits (compose/k8s restart it). So `000` from `/health/ready` = still starting or exited, `503` = listening but DB/bus unhealthy. Never build a bus outside `AddServiceBus`, and don't re-add `WaitUntilStarted` in test fixtures. Pinned by `BusStartupTests` (A3f) + `BusStartupIntegrationTests` (A4a).

### Error Handling
- HTTP: RFC 7807 `application/problem+json` for all error responses.
- Messaging: MassTransit retry policy + error queues; consumers must be safe to redeliver (idempotent), never swallow poison messages silently.
- Money endpoints accept an `Idempotency-Key` header; ledger corrections are reversing entries, never updates.

### Domain invariants (non-negotiable)
- Money = integer minor units + ISO 4217 code; never floating point.
- **Prices are FINAL shelf prices per currency (ADR-0038)**: on tax-inclusive regimes (AU GST, EU VAT) the tenant-entered price CONTAINS the tax (checkout extracts `amount × bps/(10000+bps)` informationally and charges the listed amount); on exclusive regimes (US sales tax) checkout ADDS `amount × bps/10000`. Every admin price-entry field must carry a tooltip stating this.
- **Enums cross HTTP as NUMBERS** (System.Text.Json minimal-API default; all existing clients — admin Blazor DTOs, storefront normalizers, seeds — expect numeric). Clients must send the numeric member value (e.g. `PaymentProviderMode.Test = 1`), never the name string. Do NOT add `JsonStringEnumConverter` globally: it flips response payloads to strings and breaks every int-typed client DTO. Malformed bodies (wrong enum shape, bad JSON) return **400 problem-details naming the parameter** via the shared `UseApiProblemDetails` (`BadHttpRequestException` → its status), never a 500 — pinned by `PaymentAccountAdminTests.Malformed_body_is_a_400_problem_not_a_500`.
- Every ledger transaction balances (Σ debits = Σ credits) — DB-constraint enforced.
- Order line items carry a typed `FulfilmentType` (`Unassigned` allowed) + `BillingMode` + resolved `SupplierId` (ADR-0028) — one shared supply vocabulary in `BuildingBlocks.Contracts.Supply`, not the old per-service `FulfillmentSource` enum.
- Stock has a single owner: Fulfillment `InventoryItem`. Catalog `Variant.StockQuantity` is a read-model projection (`InventoryAvailabilityChanged`), never edited directly (ADR-0028).
- **Admin mutations emit audit**: every admin-facing mutation records a local hash-chained audit entry AND publishes `AuditEntryRecorded` in the SAME unit of work as the mutation (bus outbox) — the Audit service is a read-only projection; the owning service's chain stays authoritative (mt6_1/mr_8).
- **PaymentMode is fail-closed (ADR-0039)**: resolved mode = host `Payments:Mode` ceiling × account mode; a Production host refuses Test accounts, Sandbox refuses Live, and boot guards refuse `Mode=LocalMock`/`AllowMockEmail=true` outside Development. Never bypass `PaymentModeResolver`/`PaymentModeGuard`.
- **Product status gates public visibility**: only `ProductStatus.Active` products appear in public search/detail (`Inactive` → filtered/404); a product missing a price in the requested currency is likewise hidden (ADR-0038). Admin surfaces see everything.
- **Every order belongs to a real storefront**: checkout rejects the gateway's synthetic default storefront (`…0101`) with 400; any new order-creating path (seeds, E2E helpers, live flows) must attribute a real store or skip.
- IDs are UUIDv7.

Money changes: before shipping anything touching pricing, promotions, tax or subscriptions, trace the number into refunds, renewals and a second storefront sharing the currency — see the Money section of `docs/reference/engineering-gotchas.md`.

---

## Definition of Done

- Tests pass: `dotnet test 3commerce.sln` (incl. integration where touched)
- Lint/typecheck pass: `dotnet format --verify-no-changes`; storefront `pnpm lint && pnpm exec tsc --noEmit`
- Docs updated: ADR for any architectural decision; API contract files for any endpoint change; Project Structure section if layout changed; PRD only on scope change (with explicit user approval)

---

## Testing

- **Run tests**: `dotnet test 3commerce.sln` (unit) · `dotnet test tests/ --filter Category=Integration` (Testcontainers; Docker required)
- **Test location**: per-service `tests/` projects; cross-service integration in root `tests/`
- **Pattern**: unit tests on Domain (no infra); integration tests against real Postgres + RabbitMQ via Testcontainers; saga tests via MassTransit test harness; property tests for the ledger balance invariant; chaos test (kill service mid-saga → terminal state on restart)

---

## Validation

```bash
dotnet build 3commerce.sln && dotnet format --verify-no-changes && dotnet test 3commerce.sln
# if storefront touched:
cd src/Storefront && pnpm lint && pnpm exec tsc --noEmit && pnpm build
```

---

## Key Files

| File | Purpose |
|------|---------|
| `docs/prd/PRD.md` | PRD index — load sections on demand only (see PRD Loading Rule) |
| `docs/prd/3commerce/04-mvp-scope.md` | Authoritative in/out-of-scope checklist |
| `docs/prd/3commerce/06-architecture.md` | Service boundaries, messaging rules, repo layout target |
| `docs/prd/3commerce/15-appendix.md` | Decision log (what was rejected and why) + launch blockers |
| `docker-compose.infra.yml` | Local bare-run infra (core + `portals`); with the borrowed LGTM services it forms the all-or-nothing set in `scripts/lib/infra.sh` |
| `src/BuildingBlocks/Contracts/` | Message contracts + stream envelope/fact contracts — version additively, never break consumers |
| `scripts/e2e-verify.sh` | Full regression command (automated + `--live` user journeys); keep current per the test-list rule |
| `.envrc` | direnv env vars (secrets stay in `.envrc.local`/user-secrets, git-ignored) |

---

## On-Demand Context

| Topic | File |
|-------|------|
| What's built / deferred / open | `.ai-shared/PROJECT_STATE.md` |
| CI format/restore failures, integration-test flakes, E2E seeds, ledger postings, dev-stack hazards — read before pushing | `docs/reference/engineering-gotchas.md` |
| Building front-end components | `docs/reference/components.md` |
| Building API endpoints | `docs/reference/api.md` |
| Feature scope questions | `docs/prd/3commerce/04-mvp-scope.md` |
| FR-/NFR- requirement IDs | `docs/prd/3commerce/11-success-criteria.md` |
| Build order / current phase | `docs/prd/3commerce/12-implementation-phases.md` |
| Auth/security constraints | `docs/prd/3commerce/09-security-configuration.md` |
| Endpoint conventions | `docs/prd/3commerce/10-api-specification.md` |
| Deferred features ("not now" list) | `docs/prd/3commerce/13-future-considerations.md` |

---

## Boundaries (Do NOT)

- Don’t change CI/infra without explicit instruction
- Don’t refactor unrelated modules during feature work
- Don’t introduce new dependencies without justification
- No secrets in logs or commits
- Don’t query another service's database — cross-service data arrives via events only
- Don’t put domain logic in `BuildingBlocks` — contracts and plumbing only
- Don’t hand-roll cryptography or session-token generation — vetted libraries only (Argon2id, CSPRNG)
- Don’t let card data touch any server — Stripe Payment Element only (SAQ-A)
- Don’t call Stripe/issue refunds outside the saga/ledger path — the ledger must never silently diverge
- Don’t build a feature still deferred in PRD §13 (e.g. a dedicated search engine, social login, marketplace/Stripe Connect) without asking — but §13 lags the code: MFA, the Polar adapter, Helm/k8s and promotions have shipped, so check `docs/adr/adr_index.md` before treating a §13 item as unbuilt
- Don’t auto-load the full PRD — follow the PRD Loading Rule

---

## Notes

- **Canonical ports:** services 5101–5113 + Notifications worker 5114 — the authoritative map is `scripts/lib/services.sh`, don't copy it here. Gateway 8080 · Storefront 3000 · Admin 5200 · SupplierPortal 5300 · Postgres 5432 · RabbitMQ 5672 (UI 15672; `guest/guest` is the Development-only broker account — non-Development deploys use a generated one, `docs/ops/secrets.md`, ADR-0099) · GlitchTip 8000 · Pyroscope 4040.
- **Namespaces:** projects are `3commerce.*` but namespaces are `ThreeCommerce.*` (C# forbids digit-leading namespaces; mapped in `Directory.Build.props`).
- **MassTransit is pinned to 8.x** (open-source line) — v9+ is commercially licensed; do not bump without a license decision (see `Directory.Packages.props`).
- **Local tooling:** .NET SDK lives in `~/.dotnet` (user-local install; PATH/DOTNET_ROOT via `.envrc`/direnv). Docker runs via **colima** (`colima start`) — Docker Desktop is installed but its daemon doesn't start headlessly. The dev colima VM is **10 GiB / 4 CPUs** (`colima stop && colima start --cpu 4 --memory 10`; resized 2026-12-01 because Loki was OOM-killed with ~1 GB free (#365) and `build-images.sh`'s 8 GiB preflight failed — Docker reports MemTotal ≈ 9.7 GiB for a 10 GiB VM, so 9 GiB is the floor for that preflight). The bare-run stack (full infra incl. GlitchTip + Pyroscope + services + frontends, seeded) peaked at 3903–4479 MB (ADR-0068, measured on the old 6 GiB VM) — re-measure when the infra set grows. Local Postgres runs with `max_connections=300` (infra/db compose files, Helm): 14 databases × Npgsql pools (default max 100) exhausted the default 100 under a heavy Playwright run (`53300 too many connections`).
- Service health endpoints (`/health/live|ready`) are internal-only; the gateway returns 404 for any `/api/*/health*` path.
- Stripe runs **test mode only** and Xero journals go to a logging client (`LoggingXeroClient`) until a legal entity exists (launch gate, not build gate) — see PRD Appendix B.
- Currency and tax are per storefront (ADR-0038; currencies come from the Entity registry, ADR-0046), tax via `ITaxStrategy` — jurisdiction is unknown until company registration; never hardcode either.
- Microservices were chosen knowingly for learning value (PRD decision #5); keep each service internally simple — complexity budget is spent on the seams.
- ADRs are numbered sequentially in `docs/adr/` — take the next number after the last entry in `adr_index.md`. API contracts live in `docs/api/` (OpenAPI JSON per service + `api_contracts_index.md`).
