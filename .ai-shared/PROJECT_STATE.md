# Project State

Where 3commerce stands. Read on demand — `AGENTS.md` holds the rules, this file holds the status.
Execution status per task lives in `.ai-shared/plans/plan_status_executions.md`; decisions in
`docs/adr/adr_index.md`. Update this file when a milestone lands, not per task.

Last updated: 2026-12-27 (`main` = `test` = `dfe9c5f6`, #400 — audit phases A–D released; `develop` = `e7bd74e2`, #417 — phase E merged except E16/E17/E18, unreleased)

## Built

- **MVP (Phases 1–4)** on dev/test rails: custom auth, catalog + search, cart + checkout saga,
  append-only double-entry ledger, provider-abstracted payments (mock for keyless dev, Stripe
  sandbox), refunds, Fulfillment shipments, Support + RMA saga (single refund path), Xero summary
  journals (behind `IXeroClient`; the registered client is still `LoggingXeroClient` — the real
  OAuth2 client is a launch-gate swap). PRD conformance A−→A (`docs/reviews/prd-vs-implementation.md`).
- **Post-MVP backlog BL-1..BL-11**: guest→account, admin catalog CRUD, admin Orders + storefront
  account screens, NFR-2/5/7 asserted by tests, per-line server-derived RMA, app-tier Dockerfiles,
  BL-11 dev-secret launch gate.
- **Containerized launch (ADR-0021)**: `scripts/launch.sh` over `docker-compose.yml` (EF-bundle
  migrator); Helm chart `deploy/helm/3commerce`, `kind`/CI-validated (+ kubeconform of the dev and
  prod values, incl. the observability objects); optional PgBouncer (ADR-0032).
- **Multi-tenant platform (2026-07)**: strict multi-tenancy + RLS, storefront lifecycle with
  per-storefront currency/tax (ADR-0038), per-currency shelf prices, product-status public gating,
  payment provider registry + fail-closed modes (ADR-0039), payment accounts / supplier payouts /
  webhook-secret registry, MFA (TOTP + tenant policy), cross-service audit projection, the CLI with
  real auth, analytics + content publishing, Mission Control live bus stats, and the extracted
  Marketing / Pricing / Audit / Workflow / Entitlement / Usage services (ADR-0030) — 13 DB-owning
  services in total (`scripts/lib/services.sh`).
- **Platform plumbing**: two-lane messaging — RabbitMQ bus + Kafka durable stream lane (ADR-0034; the stream lane is
  library-only — hardened per the 2026-12-23 amendment but NOT wired by any service yet, wiring is future work);
  self-hosted Valkey for sessions, rate limiting and idempotency (ADR-0044); currency registry with
  variable-decimal money (ADR-0046); per-currency, per-storefront ledger attribution (ADR-0040/0045);
  per-store order costs, chargebacks and estimated margin (ADR-0041); scheduled job manager.
- **Supply + suppliers (2026-08)**: Offers, inventory, carriers, dropship (ADR-0028); carrier and
  product-type policy (ADR-0042); storefront-scoped carriers/payments + go-live gate (ADR-0043);
  Admin Suppliers page, supplier self-service with approval lock, storefront-scoped windowed offer
  prices (ADR-0047), approval-gated availability (ADR-0048), warehouse collect (ADR-0049),
  per-country ship-to rules (ADR-0050).
- **Pricing & promotions (2026-09)**: storefront discount (ADR-0053), threshold promotions (ADR-0051), coupon
  codes (ADR-0052), cart-preview parity (ADR-0054), discounted refund basis + storefront-scoped tax (ADR-0055),
  refunded orders keep their redemption (ADR-0056), renewal price + introductory promotions (ADR-0057);
  checkout enforces the storefront currency and Catalog's offer gate, one offer decides a line's price,
  supply and cost (ADR-0059).
- **Messaging correctness (2026-10)**: one receive endpoint per service — no more competing consumers
  (ADR-0060, #288) with the `tools/order-confirmed-backfill` operator tool for what was split; services
  bind their port only once their bus is up (ADR-0061); order-partitioned consumers; outbox delivery
  under READ COMMITTED.
- **Subscriptions + usage billing (2026-10/11)**: renewals priced for the whole line (qty × price) and
  taxed (exclusive regimes add tax); unsettled/3DS renewals go PastDue with dunning retries on days 1/3/7
  and a storefront complete-payment page; renewal and usage charges are payments (refundable by charge
  reference, partial refunds, disputes reverse their own tax; refund from the admin renewal history);
  usage auto top-ups charge the default saved card off-session (add-a-card email when there is none)
  and an unpaid usage charge has an on-session pay page; saved cards with a billing address;
  `PaymentCustomers` and saved cards under FORCE RLS; refunds require `payment.refund` via the PEP.
  Operator renew/cancel need `subscription.manage` (renew: step-up, Idempotency-Key, bill-early confirm, never a
  cancelled one); earlier 3DS intents are cancelled before a new attempt, a late success for a closed period is
  booked + auto-refunded, and a full refund / lost chargeback cancels the subscription + revokes access (ADR-0096).
- **Tax invoicing phase 0 (ADR-0063, 2026-10/11)**: per-line tax breakdown behind `ITaxStrategy` (P1);
  EU OSS-aware strategy with a versioned EU-27 rate table (P1b) + follow-ups — OSS renewals at the
  destination rate, special territories / Northern Ireland, per-line destination for mixed carts,
  threshold crossing, one OSS liability account per Member State; seller tax identity (P2); bill-to +
  business buyer identity (P3/P3b); renewal/usage tax + settled-charge events (P4/P4b); invoicing facts
  on `OrderConfirmed` (P5); manual services taxed where performed.
  Not started: invoicing phase 1 (the gapless tax-invoice / credit-note series and PDFs, ADR-0063 § 11) — designed, no tracker rows yet.
- **Payments provider resolution (2026-11)**: the checkout settlement account resolves in the order's
  tenant, not the host default (#352); renewals and usage charges deliberately stay on the host-default
  provider (owner decision 2026-11-26, ADR-0039 amendment, #353).
- **Observability (2026-10/11)**: release identity on every service's telemetry and image (ADR-0064);
  self-hosted LGTM backend + collector, Faro receiver, 12-month security logs, email alerting, tail
  sampling (ADR-0065); .NET DB/messaging/runtime instrumentation, Blazor portals, Kafka traceparent;
  anonymous storefront RUM via the `/rum` relay + SSR tracing (ADR-0066); GlitchTip error inbox
  (ADR-0067); Pyroscope continuous profiling (ADR-0068); deploy markers + SLO dashboard (ADR-0069);
  25 alert rules covering outages + money (services, Postgres, RabbitMQ, disk, outbox, checkout, webhooks, payments,
  ledger) with hard memory caps on Loki/Tempo/Mimir/collector (ADR-0089) — all on by default in the dev infra set. Alert recipient lives in `deploy/observability/alerting.env`
  (placeholder `test@test.com` until the owner names the real address).
- **Audit remediation (2026-12, ADR-0071..0106, PRs #369–#417)**: the owner's read-only audit of `b1337fce` was fixed
  in five phases (plan `.ai-shared/plans/audit-2026-12-remediation.md`; status per row `audit_*` in the tracker).
  **A money integrity** (released): server-quoted shipping + parcels, real-storefront checkout, durable checkout timeout,
  checkout `Idempotency-Key`, early webhooks retried, orphan/late payments auto-refunded, RMA refund tax, stock
  reservation, unsellable products refused. **B security** (released): signed client IP + auth rate limits, JSON-LD
  escaping, Secure cookies + CSP/headers, hidden-store visibility, real sign-out, step-up MFA. **C operations**
  (released): backup/restore/DR (ADR-0086), deployable Helm prod values, 25 core alerts, rollback runbook, release
  tooling that cannot hang, robust dev bring-up. **D tenant scoping** (released): Payments + admin surfaces bound to the
  acting tenant, platform staff as an explicit flag, webhook secrets platform-only. **E remaining** (on `develop`, not
  yet promoted): payments/usage concurrency, subscription renew/cancel/refund safety, Stripe fees + delivered refunds,
  every admin mutation audited, low-severity security, read-model versioning, stock-mirror integrity, durable
  notifications, Valkey timeouts, Kafka lane marked unwired, keyset paging, admin confirm steps, storefront SEO/a11y,
  test gaps + flake root-causes, docs drift, dependency currency (E17, ADR-0107). E18 (demo seed row) is still pending.
- **Tooling + release flow**: feature → `develop` → `test` → `main` with fast-forward promotions
  (ADR-0058, `scripts/promote.sh`, `scripts/pr-merge-on-green.sh`); all-or-nothing local infra
  (`scripts/lib/infra.sh`); screenshot history (`scripts/screenshots/`); orphan-safe dev stack scripts;
  self-cleaning subagent worktrees; `scripts/e2e-verify.sh` as the full regression command.

## Deferred upgrades

Majors held back on purpose (reasons + breaking changes in ADR-0107; each is silenced in `.github/dependabot.yml`):
the .NET 11 line (EF Core / ASP.NET / Extensions / Npgsql 11, `Microsoft.Bcl.Cryptography` 11, dotnet 11 images) and
`Microsoft.OpenApi` 3 — the stack stays on .NET 10 LTS; **OpenTelemetry 1.21+** (needs `System.Diagnostics.DiagnosticSource`
11 on net10 — owner may accept it); **MassTransit 9** (licence); **Quartz 4** (ADO job-store schema migration + API and
cron/DST changes — its own work package); **TypeScript 7** and **ESLint 10** (typescript-eslint / React-plugin peer
ranges); `@opentelemetry/api` 1.10 (OTel JS SDK peer range). Stripe.net 53's new API version (2026-12-16.endive) is
verified against fakes only until the live-credentials gate.

## Still deferred (launch gates)

Non-code gates from `docs/prd/3commerce/15-appendix.md` Appendix B: company registration (live
Stripe keys, Xero production org + the real OAuth2 Xero client, home EU Member State), supplier
contract, operator MFA enrollment, external pen test, live carrier/provider credentials + rotated
secrets, and a managed cloud cluster. Plus the real alert-email recipient (above), Invoicing phase 1
before invoice-requiring jurisdictions, and the two code gates added 2026-11-30: the daily reconciliation
job (R-3) and guest signed order/ticket links (see Open work).

Note: `docs/prd/3commerce/13-future-considerations.md` lags the code — MFA, the Polar adapter,
Kubernetes (Helm) and promotions are listed there but have shipped. Check the ADR index before
treating a §13 item as unbuilt.

## New launch prerequisites (from the audit remediation)

Every non-Development deploy now **fails closed** without these (full table: `docs/ops/secrets.md`; Helm Secrets via
`deploy/helm/make-secret.sh`, compose prod via `scripts/rotate-secrets.sh` / `deploy/.secrets.prod`):
`StorefrontAccess__SigningKey` (Catalog + Ordering; without it password/preview stores stay unreachable),
`Mfa:SecretKey` (Identity refuses to start on the dev key), `Admin:AllowedIPs` (admin IP allowlist, ADR-0084),
the `ClientIp` signing key (Gateway + storefront + portals, ADR-0081), the postgres-exporter Secret, the per-service
DB passwords Secret (`3commerce-db`), the RabbitMQ credentials Secret (`3commerce-rabbitmq`, replaces `guest`), and
`GRAFANA_ADMIN_PASSWORD`. Helm prod additionally needs `image.tag` and `postgres.externalHost`.
The Kafka stream lane is **unwired**: no service produces or consumes it (E11, ADR-0034 amendment).

## Open work

`grep -nE '\| (pending|in_progress|blocked) \|' .ai-shared/plans/plan_status_executions.md` — as of
2026-11-30 two owner-decided pre-launch items (PRD Appendix B.6/B.7) plus the EU cross-border B2C tax items waiting on the owner's tax adviser:

- `reconciliation_job_r3` (pending) — launch gate: daily ledger vs Stripe vs Xero reconciliation job
  (PRD risk R-3); not built.
- `guest_signed_order_links` (pending) — launch gate: signed links for guests to view an order/ticket; not
  built (guests have only the anonymous order-status page; support self-service needs an account).

- `eu_vat_rate_table_tedb_verification` (pending) — launch gate before EU cross-border B2C: verify every
  `EuVatRateTable.Current` row against the Commission's TEDB as of the EU go-live date.
- `tax_p1b_followups_reduced_rates` (pending) — reduced VAT rates via a Catalog product VAT category;
  needs adviser-verified reduced-rate rows. Both rows are parked until EU-market entry (owner, 2026-12-01);
  adviser brief: `docs/reference/eu-vat-adviser-brief.md`.
- `tax_p1b_followups` (in_progress) — the parent row; done when the reduced-rates part is.

Open items left by the audit remediation (owner decisions or follow-ups; no tracker rows of their own):

- Admin/SupplierPortal labels are fully translated (E19, no English fallback, pinned by A3zz28); the translations are
  machine-made, so a native-speaker review (yue and zh first) is recommended before launch.
- Xero per-refund posting has no retry (E15 note) — a failed per-refund journal is not re-attempted.
- Support tickets carry no tenant (ADR-0093), so the admin ticket surface cannot be tenant-scoped yet.
- Billing-schedule and Xero-sync endpoints are not tenant-bound (E5 note).
- HSTS `preload` is deliberately off — owner decision before enabling (B3).
- Container registry (D6): Helm prod images are build-only, no push to GHCR yet — owner decision before CI publishes (ADR-0088).

## Where to look

- Frontend wiki: `docs/help/index.html`; analysis: `docs/help/project-analysis.html`
- Engineering gotchas (CI, tests, money, dev stack): `docs/reference/engineering-gotchas.md`
- Observability audit and its follow-ups: `docs/reviews/observability-capability-audit.md`;
  runbook `docs/runbooks/observability.md`
