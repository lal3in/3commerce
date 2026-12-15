# Observability runbook — collector, LGTM backends, alerts (ADR-0065, ADR-0089)

What runs where, how to check it, and what to do when an alert email arrives. Decisions: ADR-0065 (Q1–Q8),
ADR-0029 (SLOs), ADR-0064 (release identity). Messaging-specific operations: `messaging-observability.md`.

## Map

| Piece | Dev (compose `observability` profile, started by `dev-up.sh`) | Production (Helm) |
|---|---|---|
| Collector | `3commerce-otel-collector` · OTLP `:4317`/`:4318` · Faro `:8027` · health `:13133` · config `deploy/observability/otel-collector-config.yaml` | `otel-collector` Deployment + ClusterIP Service (same ports) · `deploy/helm/3commerce/templates/observability.yaml` |
| Logs | Loki 3.3.2 `:3100`, filesystem | `loki` release (grafana-community/loki 21.3.1), S3, gateway `loki-gateway.observability.svc` |
| Traces | Tempo 2.6.1 `:3200`, local disk, 48 h | `tempo` release (grafana-community/tempo 3.2.1), S3, 14 d |
| Metrics | Mimir 2.14.1 `:9009` (+ Prometheus scrape view) | `mimir` release (grafana/mimir-distributed 6.2.2), S3, 13 months, gateway `mimir-gateway.observability.svc` |
| Grafana | `:3001` (admin / `GRAFANA_ADMIN_PASSWORD`) | `grafana` release (grafana-community/grafana 14.5.0), `kubectl -n observability port-forward svc/grafana 3001:80` |
| Alert rules | `deploy/observability/grafana/provisioning/alerting/` | same files, ConfigMap `grafana-alerting` |
| Error inbox (ADR-0067) | GlitchTip 7.0 `:8000` (infra `portals` set; sign-in in `deploy/observability/glitchtip/glitchtip.env`), shared Postgres db `glitchtip` | `glitchtip` release (glitchtip 9.2.0), managed Postgres, `kubectl -n observability port-forward svc/glitchtip 8000:80` |
| Profiles (ADR-0068) | Pyroscope 2.4.4 `:4040` (borrowed observability service, filesystem, 7 d); .NET profiles only from Linux containers | `pyroscope` release (grafana/pyroscope 2.4.4), S3, 14 d, tenant `3commerce`; app chart `profiling.enabled` (values-prod) |

Tenant: production backends are multi-tenant; everything is written and read with `X-Scope-OrgID: 3commerce`.

## Health checks

```bash
scripts/doctor.sh                 # local: collector, Faro receiver, Grafana, alert rules (expected = rules.yml, 25), GlitchTip + issues, Pyroscope, postgres-exporter
scripts/host-check.sh local       # + Loki/Tempo/Mimir /ready, Prometheus, alert rule count
scripts/check-alert-rules.sh      # every rule provisioned, none in evaluation error, every query runs, source metrics present (e2e-verify L20e)
curl -s localhost:13133/          # collector: {"status":"Server available", …}
curl -s -o /dev/null -w '%{http_code}\n' localhost:8027/   # Faro receiver: 405 (GET) = listening
curl -s -u admin:admin localhost:3001/api/v1/provisioning/alert-rules | grep -o '"uid":"tc-[^"]*"'
```

Production: `kubectl -n <app-ns> get pods -l app=otel-collector`, `kubectl -n observability get pods`.

## Installing / upgrading production

1. Buckets: `3commerce-loki-{chunks,ruler,admin}`, `3commerce-tempo-traces`, `3commerce-mimir-{blocks,ruler,alertmanager}`.
   No bucket lifecycle rule shorter than the retention — the backends expire data themselves.
2. Secrets in `observability`: `lgtm-object-storage` (`AWS_ACCESS_KEY_ID`, `AWS_SECRET_ACCESS_KEY`; skip with
   workload identity), `grafana-admin` (`admin-user`, `admin-password`), `grafana-alerting` (`ALERT_EMAIL_TO`,
   `GF_SMTP_HOST`, `GF_SMTP_USER`, `GF_SMTP_PASSWORD`, `GF_SMTP_FROM_ADDRESS`). In the APP namespace, for the Postgres
   alerts (ADR-0089): a `pg_monitor` role on the managed Postgres (`CREATE ROLE postgres_exporter LOGIN PASSWORD '…' IN
   ROLE pg_monitor;`) and `kubectl create secret generic postgres-exporter --from-literal=PGPASSWORD='…'` — values-prod
   points `observability.postgresExporter` at it (the render fails without a Secret name for an external Postgres).
3. Review: `deploy/helm/observability/install-lgtm.sh --template` (renders to `.run/lgtm-rendered/`).
4. Install: `S3_ENDPOINT=… S3_REGION=… deploy/helm/observability/install-lgtm.sh`.
5. App: `helm upgrade --install 3commerce deploy/helm/3commerce -f deploy/helm/3commerce/values-prod.yaml`
   (`observability.enabled=true`, `backend=external`, tail sampling on). Set
   `observability.collector.clusterName` and add a cloud detector to `resourceDetectors` per cluster.
6. Verify: Grafana → Alerting lists 25 rules in folder *3commerce alerts*, none in *Error*, and *Postgres down* /
   *RabbitMQ down* are Normal (they alert on NO data — a missing scrape is loud); Explore → Loki
   `{service_name="identity"}` returns logs; `{log_category="security"}` returns auth logs once any are written.

Changing the alert recipient: edit `ALERT_EMAIL_TO` in `deploy/observability/alerting.env` (one file for dev and prod;
placeholder `test@test.com`), then restart Grafana in dev or re-run `install-lgtm.sh` in prod — provisioning re-reads
it at start. Test it from Grafana → Alerting → Contact points → *ops-email* → Test.

## Changing the collector config

Edit the dev file and the Helm template **together** (shared processors are verbatim copies), then validate with
the pinned binary (`otelcol-contrib` 0.165.0 from the release page):

```bash
otelcol-contrib validate --config=deploy/observability/otel-collector-config.yaml
helm template t deploy/helm/3commerce -f deploy/helm/3commerce/values-prod.yaml -s templates/observability.yaml \
  | awk '/^  config.yaml: \|/{f=1;next} f&&/^[^ ]/{f=0} f' | sed 's/^    //' > /tmp/c.yaml && otelcol-contrib validate --config=/tmp/c.yaml
```

A clean start logs no `deprecated` warning. Upgrading the collector: re-check
`gh api repos/open-telemetry/opentelemetry-collector-releases/releases/latest`, read the release notes for
removed aliases/keys, bump `docker-compose.yml` and `values.yaml` together.

**Scaling the collector:** tail sampling requires every span of a trace on one instance — keep `replicas: 1`, or put
a `loadbalancing` exporter tier (routing by trace id) in front of N sampling collectors.

## Alerts

Every rule links here (`runbook_url`). Severity `page` repeats hourly, `ticket` every 12 h.

### HTTP 5xx rate above 1 percent
SLO (ADR-0029): < 1 % per service over 5 min. Open *Services (RED)* for the service, then Explore → Tempo with
`{ resource.service.name = "<svc>" && status = error }` to read a failing trace, and its logs via *Logs for this
span*. Common causes: a dependency down (Postgres/RabbitMQ/Valkey — check the platform alerts), a bad release
(the purple *Deploy* marker on the graph — ADR-0069 — or the RED *Running releases* table shows which
`service_version` started failing → roll back). The *SLOs* dashboard shows how much of the month's error budget it cost.

### p95 latency
Catalog reads > 500 ms, other reads > 800 ms for 10 min. Find the route in the alert label, open a slow trace in
Tempo (latency > threshold — prod keeps every one of them via tail sampling), look for the long span (DB query,
downstream HTTP, lock wait). Check DB load and the PgBouncer pool (ADR-0032) if many routes are slow at once.
A *Deploy* marker just before the rise points at the release; the *SLOs* dashboard's headroom bar shows which
services are near their target.

### Messages in an _error queue
A message failed every retry and was moved to `<queue>_error` (MassTransit). It will not be retried by itself.
Read it in the RabbitMQ UI (`:15672` → Queues → `<queue>_error` → Get messages: the `MT-Fault-*` headers carry the
exception), fix the cause, then move it back (shovel to the source queue) — the consumer is idempotent
(`messaging-observability.md`). The per-queue metrics come from the collector's `prometheus/rabbitmq` receiver (job `rabbitmq-queues`, `rabbitmq:15692/metrics/detailed?family=queue_coarse_metrics`); no data for this rule means that scrape is failing — check the collector logs and that the broker's `rabbitmq_prometheus` plugin answers on `:15692`.

### Error log spike
More than 20 error/critical log records from one service in 5 min. Logs overview dashboard → filter the service;
each record carries `trace_id` → jump to the trace.

### Valkey down
`redis_up < 1` (exporter view) or `redis_unavailable_total` rising (services' view). Sessions fall back to Identity,
rate limiting fails open/closed per partition (ADR-0044). Check the Valkey container/pod, memory and evictions on
the *Redis overview* dashboard.

### OTel collector down
No collector heartbeat **stored** for 5 min: **telemetry is being lost**. Two causes:
1. **The collector is down.** Dev: `docker logs 3commerce-otel-collector` (a config error stops it at boot — validate
   as above). Prod: `kubectl logs deploy/otel-collector`; an OOM restart means raise
   `observability.collector.resources.limits.memory` (memory_limiter keeps 80 % of it; dev caps it at 512M).
2. **The collector is up but Mimir refuses its samples.** First check
   `curl -s localhost:9009/metrics | grep cortex_discarded_samples_total` (prod: the distributor pods' `/metrics`).
   `reason="per_user_series_limit"` = the tenant's active-series ceiling is full and EVERY new series is dropped — and
   every restart of anything mints new series (a new `service_instance_id`), so it is exactly the freshly restarted
   collector and services that vanish. That was the 2026-12-10 "flap" (ADR-0089): ~50 min without OTLP metrics until
   head compaction freed series. The ceiling is `max_global_series_per_user` (300k: `deploy/observability/mimir.yaml`,
   `values-mimir.yaml`, the in-chart Mimir); raise it if `cortex_ingester_active_series` sits near it. Other reasons
   (`rate_limited`, `out_of_order`) point at the ingestion limits. In prod also check the `mimir-distributor` and Kafka pods.

A query that FAILS (Mimir down or still starting) is not this alert: every rule has `execErrState: Error`, so Grafana
raises its own *DatasourceError* alert, named after the rule, instead.

### Outbox backlog
The oldest message in a service's transactional outbox has waited > 5 min for the broker (`messaging_outbox_oldest_age_seconds`,
sampled every 30 s from `<schema>."OutboxMessage"`; `messaging_outbox_pending` is the count). The service committed the
write but its event has not left: projections, sagas and emails downstream are stalled. In order: *RabbitMQ down* /
*RabbitMQ resource alarm* firing? The service's log (`.run/<svc>.log`, `kubectl logs`) for `BusOutboxDeliveryService`
errors — a message the broker refuses blocks its batch. A burst (a catalog import) shows a high count but a low age.

### Service down
A service that reported in the last day has sent no readiness heartbeat (`service_health_ready`, every 30 s from every
.NET process — the 13 services, Notifications, gateway, Admin, SupplierPortal) for 3 min. Dev: `scripts/doctor.sh`
(lists the down service + its last error lines from `.run/<svc>.log`). Prod: `kubectl get pods`, `kubectl describe pod`
(CrashLoopBackOff / OOMKilled / ImagePullBackOff), `kubectl logs --previous`. Gated on a collector that has been up for
10 min, so a fresh bring-up does not fire while the services are still starting. A service retired on purpose clears after
a day; silence it until then. The storefront (Node) is not covered by this rule — its outages show as 5xx at the gateway.

### Service not ready
A service runs but one of its readiness checks fails (`service_health_check_ready{check}` 0 — the checks `/health/ready`
runs: `database`, the MassTransit bus `masstransit-bus`); `/health/ready` answers 503 and Kubernetes takes it out of its
Service. `database` → see *Postgres down* / *Postgres connections*; the bus check → *RabbitMQ down*.

### Postgres down
`pg_up` 0 from postgres-exporter (dev: the infra `portals` set, `:9187`; Kubernetes: the `postgres-exporter` Deployment).
**No data also alerts**: the exporter or its scrape is missing, and without it the connection rule is blind. Dev:
`docker logs 3commerce-postgres`, `scripts/doctor.sh`. Prod: the managed instance's console (failover, storage full,
maintenance); `kubectl logs deploy/postgres-exporter` for authentication errors (the `postgres-exporter` Secret / its
`pg_monitor` role).

### Postgres connections above 80 percent
Σ backends (`pg_stat_database_numbackends`) ÷ `max_connections` (300) > 80 % for 5 min; at 100 % every new connection
fails with `53300`. Budget (ADR-0087): 14 DBs × `Maximum Pool Size=16` = 224, the rest for GlitchTip, pgAdmin,
migrations and psql. Who holds them: `SELECT datname, usename, state, count(*) FROM pg_stat_activity GROUP BY 1,2,3
ORDER BY 4 DESC;`. More replicas of a service multiply its pool — re-check the sum (`ConnectionPoolBudgetTests`) or put
PgBouncer in front (ADR-0032).

### RabbitMQ down
The collector's scrape of the broker's `rabbitmq_prometheus` endpoint (`rabbitmq:15692`, in-process in the broker)
fails: the broker is down or unreachable. **No data also alerts**: without this scrape the *_error queue* rule is inert
(audit ops 13 — it was, in production, until ADR-0089 added the scrape to the Helm collector). Dev:
`docker logs 3commerce-rabbitmq`; prod: `kubectl logs deploy/rabbitmq`. Services keep their writes in the outbox
meanwhile (*Outbox backlog* follows); nothing is lost while their databases are up.

### RabbitMQ resource alarm
The broker set its free-disk or memory watermark alarm (`rabbitmq_alarms_*_watermark` 1) and **blocks every publishing
connection** until it clears. Disk: free space on the broker's volume (*Disk almost full*; `rabbitmq-diagnostics
status`). Memory: a queue with millions of messages and no consumer (RabbitMQ UI → Queues, sort by messages).

### Disk almost full
The collector's root filesystem is > 85 % used (`system_filesystem_utilization_ratio`, hostmetrics). In dev that is the Docker
data disk inside the Colima VM, which every named volume shares (Postgres, RabbitMQ, Loki, Mimir, Tempo):
`docker system df`, then prune build cache/images (`docker builder prune`) — never `docker volume prune` (it deletes
the databases). In Kubernetes it is the disk of the node the collector runs on; the PVCs (Postgres in-cluster, RabbitMQ,
object store) are watched by the cloud provider's volume metrics, not by this rule.

### Checkout sagas stuck
Checkout sagas whose expiry was sent 10+ min ago and that still have not moved (`ordering_checkout_stuck_sagas`, from
the one-minute expiry sweep — ADR-0073). Their stock and payment intent stay held. The Ordering log names them (Warning,
"stuck"); look for the `checkout-state` queue's consumer and its `_error` queue. The sweep re-sends the expiry each run.

### Checkout attempts without a saga
`AwaitingPayment` attempts past their window + grace with no saga (`ordering_checkout_orphan_attempts`, ADR-0073). They
are never cancelled automatically: the saga may have finished with a paid order whose `CheckoutCompleted` is still
parked (an `_error` queue). Check the `_error` queues first, then the order ids in the Ordering log (Warning).

### Payment webhook never matched
A provider webhook gave up on finding its payment intent (`payments_webhook_unmatched_total{outcome="accepted"}` — the
24 h retry window ran out — or `expired` — the provider stopped redelivering; ADR-0075). It may be a captured payment no
order knows about. Find the event in the Payments log (Error, event id + intent id), look the intent up at the provider,
and reconcile: refund it there, or attach it to its order by hand.

### Payment webhooks waiting for their payment
Webhooks parked > 1 h waiting for their intent (`payments_webhook_unmatched_backlog`). Normally an early webhook
resolves within seconds of the authorization committing; an hour means the authorization never landed (an `authorize-payment`
`_error` queue?). Left alone they become *Payment webhook never matched*.

### Payment for a cancelled order refunded
A payment succeeded for an order that was already cancelled; it was booked and refunded in full automatically
(`payments_orphan_payment_refunded_total{trigger}`, ADR-0076, D1). Nothing to fix in the books — but each one is a
customer who saw a charge and a refund. `late_success`: the success webhook found the order cancelled (a slow 3-D Secure);
`order_cancelled`: the cancel arrived after the money moved. A burst points at checkout timeouts that are too short.

### Order on hold for a stock shortfall
A confirmed order could not be allocated in full (`fulfillment_stock_shortfall_total`, ADR-0078, D3) and is on hold —
never shipped short. Restock the warehouse (the hold re-runs allocation on release) or refund the missing lines.

### Payment failure rate above 50 percent
More than half of the last 30 min's order payments failed (min. 5; `payments_payment_outcome_total{outcome}`). Declines
are normal one by one; most of them failing points at the provider account (keys, mode, account disabled), a broken
checkout form, or card testing (many small declines from few IPs — rate limits, ADR-0081). Check the provider dashboard
and the Payments log for the decline codes.

### Refund failed
A refund was refused (`payments_refund_outcome_total{outcome="failed",reason}`): `provider_declined` (the provider said
no — insufficient balance, a disputed charge), `no_captured_payment` / `amount_exceeds_remaining` (the request does not
fit the payment). The refund saga ended Failed and the customer still waits. Fix the cause, then refund again from Admin.

### Ledger out of balance
The trial balance (Σ debits − Σ credits per currency, job `ledger-trial-balance` every 5 min →
`payments_ledger_imbalance_minor{currency}`) is not 0. Every entry is held balanced by the deferred trigger
`trg_ledger_balance`, so this means the guarantee was bypassed: the trigger dropped or disabled, a line written by hand,
a partial restore. **Stop the Xero sync** (the nightly journal would carry the error), then find the entry:
`SELECT "EntryId", sum("DebitMinor") - sum("CreditMinor") FROM payments."JournalLines" GROUP BY 1 HAVING sum("DebitMinor") <> sum("CreditMinor");`
and correct it with a reversing entry — never an UPDATE (the ledger is append-only).

### Not alerted, and why
- **Kafka down** — the Kafka lane is not wired in production (`values-prod.yaml` `kafka.enabled: false`) and its future is
  WP E11's decision (fix the lane or label it unwired); an alert waits for that.
- **Certificate expiry** — no TLS terminates inside the stack (dev is plain HTTP; production TLS is the ingress
  controller's/cert-manager's, which renew and expose `certmanager_certificate_expiration_timestamp_seconds` there).
- **Error-budget burn** — the *SLOs* dashboard shows the 1 h / 6 h burn rates (ADR-0069); the 5-minute 5xx alert pages first.
- **The containerized launch** (`launch.sh`) has no postgres-exporter or Valkey exporter; started with the observability
  profile its *Postgres down* rule shows NoData → Alerting.

## Logs missing or late in Loki (429 / 400 from the collector)

Loki says why it refused data; read that before raising anything:

```bash
curl -s localhost:3100/metrics | grep loki_discarded        # dev; prod: the loki pod's :3100/metrics
docker logs 3commerce-otel-collector 2>&1 | grep -E 'Exporting failed|Dropping data' | tail
```

| Reason (`loki_discarded_*{reason=…}`) | Collector sees | Effect | Knob |
|---|---|---|---|
| `rate_limited` | 429, `Will retry` | Delayed, not lost (retries for up to 5 min) | `ingestion_rate_mb` / `ingestion_burst_size_mb` (per tenant), `per_stream_rate_limit[_burst]` |
| `line_too_long` | 400, `Dropping data` | The WHOLE push is lost | `max_line_size_truncate: true` (set) |
| `structured_metadata_too_large` | 400, `Dropping data` | The WHOLE push is lost | collector `transform/truncate_attributes` caps each attribute at 8 KB (set) |

Sizes (2026-11-19): dev and the in-chart kind Loki 16 MB/s, burst 32 MB, 8 MB/s per stream (burst 32 MB);
production 32 / 64 / 16 / 64 MB — production writes every service as one tenant (`3commerce`). At Loki's defaults
(4 / 6 / 3 / 15 MB) a seeded dev-up's catalog import was refused ~400k lines' worth of 429s. Don't raise the dev
values much further: 64 MB/s once got Loki OOM-killed in the 6 GB Colima VM.

Query memory (2026-11-30): in that VM Loki idles ~1 GB and an all-streams `count_over_time` over a seeded stack adds 250–500 MB;
repeated, that OOM-killed Loki (exit 137) and every Loki panel in Grafana answered 400 for the 30–40 s restart. Dev bounds:
`GOMEMLIMIT=1GiB` on the container, `querier.max_concurrent: 2`, `ingester.wal.replay_memory_ceiling: 256MB`. Check
`docker inspect 3commerce-loki --format '{{.RestartCount}}'` / `docker events --filter event=oom` when panels flicker to "No data".

**Hard memory caps (ADR-0089).** `GOMEMLIMIT` is soft — Loki's cgroup still peaked at 2.4 GiB (mostly page cache) — so the
heavy observability containers have a hard compose limit; a runaway query now kills only that container
(`restart: unless-stopped` brings it back), never its neighbours in the 10 GiB VM:

| Container | Hard limit | GOMEMLIMIT | Measured peak (2026-12-10) |
|---|---|---|---|
| Loki | 1536M | 1GiB | cgroup 2.4 GiB, Go heap ≤ 1 GB |
| Tempo | 1536M | 1GiB | 851 MiB |
| Mimir | 2G | 1536MiB | 629 MiB at the old 150k-series ceiling |
| OTel collector | 512M | — (memory_limiter 80 %) | 173 MiB |
| Pyroscope, GlitchTip | 512M | — | 125 / 186 MiB |

Prometheus and Grafana stay uncapped (≤ 400 MiB). `docker stats` or `colima ssh -- cat /sys/fs/cgroup/docker/<id>/memory.peak`
to re-measure; a container that restarts with exit 137 hit its cap.

## Security logs (12-month stream)

The collector marks authentication / permission-denied logs (`log.category=security`, by ILogger category — see
ADR-0065 §3). Query: `{log_category="security"}`. Retention is the Loki `retention_stream` (8760h); deleting a
specific record early (a GDPR erasure request) is a Loki delete request:
`curl -X POST -H 'X-Scope-OrgID: 3commerce' 'http://loki-gateway.observability.svc/loki/api/v1/delete?query={log_category="security"} |= "<subject>"&start=<unix>'`.

## Browser telemetry (Faro)

The storefront relays Faro payloads from its `/rum` route to `http://otel-collector:8027/` (bare-run
`http://localhost:8027/`). The collector strips identifiers, IPs, user agents and query strings before storage
(ADR-0065 Q3). Browser data appears under `service_name="storefront"` (or the Faro app name) in Loki/Tempo; a
browser span shares the trace of the gateway request it made.

## Error inbox (GlitchTip)

ADR-0067. Every .NET process (project `backend`) and the storefront (project `storefront`) report errors to GlitchTip,
each with its release (`service.version`) and its OpenTelemetry trace id (tag `trace_id`). Alerts (rates) stay in
Grafana; GlitchTip is where an error becomes an issue to assign, resolve and watch for regressions.

**Triage an issue.** Open it, read the tags: `release` (which build — a regression flag means it came back in a newer
one), `service`, `http.route`, `trace_id`. Paste the trace id into Grafana → Explore → Tempo for the full request, and
into Loki (`{service_name="<service>"} | trace_id="<id>"`) for its log lines. A storefront issue's `support_ref` is
the reference the error page showed the shopper (digest or trace id): search by it when a customer quotes one.

**Nothing arrives.**
1. `scripts/doctor.sh` — `glitchtip :8000 200` and the issue counts. Down → `docker logs 3commerce-glitchtip`
   (the entrypoint prints `glitchtip-entrypoint:` / `glitchtip-bootstrap:` lines; a failed bootstrap stops the start).
2. Is the process configured? Bare-run services get `SENTRY_DSN` from `scripts/run-all.sh` (`SENTRY_DSN=` opts out);
   the storefront from `dev-up.sh` / `e2e-verify.sh` (`STOREFRONT_SENTRY_DSN` overrides). In Kubernetes, the Secret
   named by `errorTracking.dsnSecret` (keys `backend`, `storefront`) — it is optional, so a missing Secret silently
   means "off": `kubectl get secret glitchtip-dsn`.
3. Prove the path: `curl -s localhost:5102/health/error-probe` (any service, not in Production) answers 500 with a
   `traceId`; within seconds the backend project has an `ErrorProbeException` issue tagged with that trace id.
4. 4xx answers never appear on purpose (`ClientErrorExceptionFilter`): validation and domain failures are the
   caller's, not defects.

**Dev database.** GlitchTip uses the shared dev Postgres, database + role `glitchtip`, created by its entrypoint when
missing (fresh or existing volume). `dev-down.sh --clean` / `dev-up --fresh` wipe it with the rest; the bootstrap
recreates the projects with the same DSNs. Retention 14 days.

**Production install** (once, after `install-lgtm.sh` has installed the `glitchtip` release):
1. Secrets in `observability` first: `glitchtip-secret-key` (`SECRET_KEY`), `glitchtip-database` (`DATABASE_URL` of a
   managed Postgres ≥ 15 with `max_locks_per_transaction = 512`), optional `glitchtip-email` (`EMAIL_URL`); set
   `GLITCHTIP_DOMAIN` for the install.
2. Port-forward (`svc/glitchtip 8000:80`), sign up — the first account becomes the owner; registration is closed
   after it — create organisation `3commerce` and projects `backend` (.NET) and `storefront` (JavaScript); turn on
   "scrub IP addresses" (the default) and set the alert email under the project's alerts.
3. Hand the DSNs to the app (in-cluster host is fine — every sender is server-side):
   `kubectl -n <app-ns> create secret generic glitchtip-dsn --from-literal=backend=http://<key>@glitchtip.observability.svc/<id> --from-literal=storefront=…`
   then roll the app (`helm upgrade … -f values-prod.yaml`; `errorTracking.dsnSecret: glitchtip-dsn` is already set).

## Profiling (Pyroscope)

ADR-0068. Every .NET image carries the Pyroscope .NET profiler (a native CLR profiler, ~16 MB, checksum-pinned), inert
until the deployment turns it on: Helm `profiling.enabled` (on in `values-prod.yaml`) sets `CORECLR_ENABLE_PROFILING=1`,
`LD_PRELOAD=/pyroscope/Pyroscope.Linux.ApiWrapper.x64.so`, `PYROSCOPE_PROFILING_ENABLED=true`,
`PYROSCOPE_SERVER_ADDRESS`, `PYROSCOPE_TENANT_ID` and the profile types (CPU, allocation, lock, exception; wall time off).

**The profiler is Linux-only.** Bare-run services on macOS (the default dev mode) are never profiled; the dev Pyroscope
then holds only its own profiles (`service_name=pyroscope`). To profile a .NET service locally, run its image (Linux
container) with the env above and `PYROSCOPE_SERVER_ADDRESS=http://pyroscope:4040` on the `3commerce-data` network, or
turn it on for the containerized launch in `deploy/.env.dev`.

**Read a profile.** Grafana → Explore → Pyroscope → `service_name` = the OTel service name, profile type
`process_cpu` (or `alloc_*`, `lock_*`, `exceptions`). From a slow span in Tempo, "Profiles for this span" opens the CPU
samples of exactly that request (span profiles: `pyroscope.profile.id` on root spans).

**Nothing arrives.**
1. `scripts/doctor.sh` — `pyroscope :4040 200` and the list of profiled services.
2. The pod has the env (`kubectl exec … -- env | grep -E 'CORECLR|PYROSCOPE'`)? The profiler logs to
   `/tmp/pyroscope/` inside the container (`PYROSCOPE_PROFILING_LOG_DIR`).
3. Multi-tenant production: the pods need `PYROSCOPE_TENANT_ID=3commerce` (Helm `profiling.tenant`) and Grafana the
   same `X-Scope-OrgID`, or the profiles land in, or are read from, the wrong tenant.

**Overhead.** A few percent CPU for the default types. Turn a type off per environment (`profiling.types.*`), or the
whole profiler (`profiling.enabled=false`) — the image is unchanged either way.

**Bump the profiler.** One version and two SHA-256 sums (x86_64, aarch64) in the `profiler` stage, byte-identical in
all 17 .NET Dockerfiles (`ProfilingTests` fails otherwise); the NuGet `Pyroscope` version follows it.

## SLOs and deploy markers

ADR-0069 (SLO targets: ADR-0029). Dashboard **3commerce — SLOs** (`3commerce-slo`, same file in dev and production):

- **Availability, 30 days** per service = share of HTTP requests that are not 5xx; objective 99.5 %, so the **error
  budget** is 0.5 % of requests. *Error budget remaining* below 0 = the month's objective is already missed.
- **Burn rate** (1 h / 6 h) = 5xx ratio ÷ 0.5 %. 1 spends the budget in exactly 30 days. The 5-minute *HTTP 5xx rate above
  1 %* alert is burn rate 2; a 6-hour burn above 6 or a 1-hour burn above 14.4 empties the budget in days or hours —
  treat it like a page even if the 5-minute alert has not fired yet.
- **Latency**: the p95 panels are the latency alerts' own expressions (catalog < 500 ms, other reads < 800 ms); the
  headroom bar is worst route p95 ÷ target (> 100 % = missed now).

**Deploy markers.** Every Mimir dashboard (RED, SLOs, .NET runtime, Database, Messaging) shows a purple region
"Deploy: <service> <service.version>" for the first 15 minutes after a new version starts reporting, with the
environment and commit in its text. It is computed from the metrics (no one posts it), so it covers every way of
deploying — Helm, a rollback, a hotfix, a dev restart. A marker for an unchanged version means the service was silent
for more than 15 minutes and came back (a restart). No marker after a deploy: the new pods never reported — check
`kubectl rollout status` and the collector. At ranges wider than ~a week Grafana's step can skip a marker; the RED
*Running releases* table is the record.
