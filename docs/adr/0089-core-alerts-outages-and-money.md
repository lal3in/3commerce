# ADR-0089: Outages and money problems raise alerts

- **Status:** Accepted — implemented
- **Date:** 2026-12-11
- **Amends:** [ADR-0065](0065-self-hosted-lgtm-telemetry-alerting-and-browser-rum.md) (alert rules, collector, LGTM sizing), [ADR-0069](0069-deploy-markers-and-slo-dashboards.md) (SLO alerts stay as they are)

## Context

Audit 2026-12-03, ops findings 12–15:

- **12** — 8 alert rules (5xx rate, two p95s, `_error` queue depth, error-log spike, Valkey ×2, collector down). Nothing
  alerted on a service, Postgres or RabbitMQ being down, connection saturation, the outbox, stuck checkouts, the ledger,
  payment/refund failures or disk — although the metrics of WPs A3/A5/A6/A8 had been added "for the C3 alerts".
- **13** — the `_error` queue rule has `noDataState: OK`; if the RabbitMQ metrics are missing it is silently inert.
  Re-verified: in dev the series exist (the collector scrapes `rabbitmq:15692` since P1-5), but the **Helm collector
  scraped nothing but OTLP** — in production the rule was inert.
- **14** — "OTel collector down" fired while the collector was healthy. Re-verified from Grafana's state history and
  Mimir: on 2026-12-10 14:12–15:00 (and 21:16–21:32) every OTLP-pushed series was absent while scraped series kept
  arriving through the same exporter. Mimir's `cortex_discarded_samples_total{reason="per_user_series_limit"}` had
  discarded ~988k samples: the default 150k active-series ceiling was full. Each restart mints a new
  `service_instance_id`, i.e. a new set of series, and the old set stays in the head until compaction — 10 restarts per
  service in one day of WP verification filled it, and from then on Mimir refused every NEW series, the restarted
  collector's heartbeat included, until head compaction at 15:00. The alert was right that telemetry was being lost and
  wrong about why. (`execErrState: Alerting` also turned a query error while Mimir started into the same alert.)
- **15** — Loki had only `GOMEMLIMIT=1GiB` (soft); its cgroup peaked at 2.4 GiB, and it was OOM-killed at ~3 GB before
  (#365). No observability container except Pyroscope/GlitchTip had a hard limit; the collector's `memory_limiter`
  (80 % of its cgroup limit) therefore meant 80 % of the whole VM.

## Decision

1. **One rules file, dev = prod.** `deploy/observability/grafana/provisioning/alerting/rules.yml` stays the single source
   (install-lgtm.sh ships it as the `grafana-alerting` ConfigMap). 25 rules, each with a `runbook_url` to its own section
   of `docs/runbooks/observability.md`.
2. **Metric sources, dev and Helm alike.**
   - **Readiness heartbeat** — `HealthMetrics` (BuildingBlocks.Observability): an `IHealthCheckPublisher` runs the
     `/health/ready` checks every 30 s and records `service_health_ready` and `service_health_check_ready{check}`.
     Registered by `AddServiceHealth<T>` (13 services + Notifications) and explicitly in the gateway, Admin and
     SupplierPortal (no checks → a pure heartbeat). Chosen over a scrape target list (the services are pushed OTLP,
     bare-run dev has no stable scrape addresses) and over `target_info` (test hosts such as `release-probe` report too).
   - **Outbox backlog** — `OutboxBacklogSampler<T>` (registered by `AddServiceBus<T>`) reads the service's own
     `OutboxMessage` table every 30 s: `messaging_outbox_pending`, `messaging_outbox_oldest_age_seconds`. MassTransit's
     meter only counts sends/deliveries, which restarts reset independently.
   - **Payments** — `payments_payment_outcome_total{outcome}` (succeeded/failed/voided, recorded after the webhook commit),
     `payments_refund_outcome_total{outcome,reason}`, and `payments_ledger_imbalance_minor{currency}` from a read-only
     `ledger-trial-balance` job every 5 minutes (Σ debits − Σ credits per currency over all journal lines).
   - **Postgres** — postgres-exporter v0.21.1 (`pg_up`, `pg_stat_database_numbackends`, `pg_settings_max_connections`):
     dev in the infra compose `portals` profile (part of the all-or-nothing set, probe in `scripts/lib/infra.sh`, doctor
     + host-check); Helm `observability.postgresExporter` Deployment — in-cluster Postgres with `postgres.password`, an
     external Postgres with a `pg_monitor` role whose password Secret is REQUIRED (the render fails without it).
   - **RabbitMQ** — the Helm collector now scrapes `rabbitmq:15692` like dev (the Service exposes the port).
   - **Disk** — the collector's `hostmetrics` filesystem scraper on its own root (`system_filesystem_utilization_ratio`): the
     Docker data disk in dev (where every named volume lives), the node's container disk in Kubernetes.
3. **Rules.** Platform: service down (heartbeat seen in the last day, none for 3 min; gated on a collector up 10+ min so
   a fresh bring-up does not fire), service not ready (per check), Postgres down, Postgres connections > 80 % of
   `max_connections` (the ADR-0087 budget is 75 %), RabbitMQ down, RabbitMQ resource alarm, disk > 85 %, outbox oldest
   message > 5 min. Money: stuck checkout sagas, checkout attempts without a saga, webhooks accepted/expired unmatched,
   unmatched backlog > 1 h, orphan payments refunded, stock shortfall holds. Payments: payment failure rate > 50 %
   (min. 5 in 30 min), refund failed, ledger out of balance.
   - Sources that must exist alert on **no data** (`tc-postgres-down`, `tc-rabbitmq-down`), so a missing scrape can
     never again make a rule silently inert (ops 13). Every rule has `execErrState: Error`: a failing query is Grafana's
     own *DatasourceError* alert, never a false "X down".
   - "Any increase" uses `m - (m offset W or m * 0)`, not `increase()`: an OTel counter series is born at 1 on every
     restart (new `service_instance_id`), and `increase()` never sees that first event.
4. **Collector-down flap (ops 14).** Root cause fixed: `max_global_series_per_user: 300000` in dev `mimir.yaml`, the
   in-chart Mimir and prod `values-mimir.yaml`. The rule keeps its heartbeat query but now `for: 3m`,
   `execErrState: Error`, and its summary + runbook name both causes (collector down, or Mimir refusing samples —
   check `cortex_discarded_samples_total`). Dropping `service_instance_id` from metric labels to stop the churn was
   rejected: ADR-0064 shares one instance id across signals, and replicas need it to keep series apart.
5. **Hard memory caps (ops 15).** Compose limits from measured peaks: Loki 1536M (GOMEMLIMIT 1GiB), Tempo 1536M
   (GOMEMLIMIT 1GiB), Mimir 2G (GOMEMLIMIT 1536MiB, sized for the 300k ceiling at ~4 KB/series), collector 512M (so
   `memory_limiter` finally means something). A runaway now restarts one container instead of starving the 10 GiB VM.
   Prometheus and Grafana (≤ 400 MiB) stay uncapped.
6. **Verification.** `scripts/check-alert-rules.sh` (e2e-verify L20e): provisioned uids = rules.yml, no rule in
   evaluation error, every query executes against Mimir/Loki, and the source rules return a series. doctor/host-check
   derive the expected count from rules.yml instead of a hard-coded 8.

## Not alerted (deferred, documented in the runbook)

- **Kafka down** — the lane is off in production (`kafka.enabled: false`) and WP E11 decides whether it is fixed or
  labelled unwired.
- **Certificate expiry** — no TLS terminates inside the stack; production TLS belongs to the ingress/cert-manager.
- **PVC usage** in Kubernetes — the cloud provider's volume metrics (the collector sees one node's disk only).
- **The containerized launch** (`launch.sh`) has no postgres-exporter; with its opt-in observability profile the
  Postgres rule shows NoData → Alerting.

## Consequences

- A production install needs one more Secret (`postgres-exporter`, a `pg_monitor` role) — the render says so.
- Every .NET process runs its readiness checks every 30 s (one `SELECT 1` + the bus state) and every DB-owning service two
  indexed aggregates over its (normally empty) outbox table every 30 s; Payments one aggregate over the journal lines
  every 5 minutes.
- Dev bring-up does not page: the heartbeat rule waits for a collector up 10 minutes; source rules have `for` ≥ 2 min.
- Mimir may hold up to 300k active series (~1.2 GB in dev, within its 2G cap).
