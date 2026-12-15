# ADR-0090: Releases roll back, pods are hardened, jobs are single-flight, DB passwords are real

Status: Accepted — implemented (audit C4, ops 4/5 + messaging Jobs note + the DB-credential item carried from C2)
Extends: [0058](./0058-branching-and-release-promotion.md) (fix-forward git flow), [0061](./0061-services-wait-for-their-bus-before-serving.md) (bus wait), [0086](./0086-backup-restore-and-dr.md) (backups), [0088](./0088-helm-prod-images-and-storage.md) (images/storage), [0089](./0089-core-alerts-outages-and-money.md) (alerts)

## Context

The Helm pods had a readiness probe only (a wedged process was never restarted; slow starters leaned on a 150 s readiness
budget), one global `memory: 512Mi` limit (below Catalog's measured ~820 MiB) and no requests, no PodDisruptionBudget, and
default RollingUpdate. There was no written rollback procedure, although migrations are forward-only. Quartz runs on an in-memory
store and `[DisallowConcurrentExecution]` only holds inside one process, so a rolling deploy's old+new pods (or any scale-out)
could fire the same cron tick twice. And the chart's connection strings embedded the committed `<svc>_dev` DB passwords.

## Decision

1. **Rollback runbook** `docs/runbooks/rollback.md`: Helm (`helm rollback` / redeploy the previous SHA), compose / `launch.sh`, git
   (fix forward by revert PR, never force-push; ADR-0058), forward-only migrations (additive contract, the migration-head check, when
   a backup restore is the only way back), the new required secrets, and a checklist.
2. **Probes**: startup (`/health/live`, 5 s x 60 = 300 s, over the ADR-0061 bus wait) gates liveness (`/health/live`, dependency-free
   so a database/broker outage never restart-loops pods) and readiness (`/health/ready`). Storefront liveness is TCP. All tunable (`probes.*`).
3. **Resources**: requests cpu 100m / mem 256Mi, memory limit 768Mi, no CPU limit, `serviceResources.<name>` overrides sized from
   measured resident sets (services 250-420 MiB, Catalog 820, Ordering 570, gateway/portals ~170, storefront ~1 GiB under load).
   values-dev keeps a tiny floor so kind-deploy on a 2-core runner is unchanged.
4. **Scale knobs, off by default**: `replicas.<name>` (default 1), PDBs only for Deployments with > 1 replica (a minAvailable-1 budget on
   one replica would block every node drain), optional HPAs (`autoscaling.*`). Catalog/Support on a ReadWriteOnce object-store PVC
   refuse > 1 replica at render time.
5. **Quartz double-fire: a lock, not Recreate.** `JobExecutor` takes a Postgres **session advisory lock** per job
   (`pg_try_advisory_lock(hashtext('3commerce.job.<name>'))`, on its own connection so it spans whatever transactions the job opens;
   released explicitly, and by the server if the process dies). A second process skips its fire (logged, no run row). This covers
   EVERY scheduled job — renewals, usage period-close, scheduled-publish, usage-charge-retry, daily journal, trial balance,
   checkout-expiry, stock-expiry — with one mechanism, instead of auditing each job (checkout-expiry/stock-expiry keep their own
   transaction-scoped locks for their non-scheduled callers; renewals keep their attempt-row idempotency). `Recreate` was rejected: it
   turns every deploy into an outage to protect a property the lock gives for free, and does nothing for scale-out. The session lock
   needs a direct or session-pooled connection (not PgBouncer transaction pooling, ADR-0032); other EF providers (tests) run unguarded.
6. **Real DB credentials**: outside Development the render FAILS without `database.passwordsSecret` (a Secret with one key per service);
   pods get `ConnectionStrings__Database` (and the migrate init-container its `--connection`) from it via `$(DB_PASSWORD)`.
   `deploy/helm/make-secret.sh --db` mints it plus the `ALTER ROLE` SQL. RabbitMQ's `guest/guest` is a separate, still-open item.

## Consequences

- A hung pod is restarted; a database outage no longer cascades into restart loops; rollouts keep capacity (maxUnavailable 0).
- Multi-replica services never double-run a job. A job whose process holds the lock past a crash is released when its connection closes.
- Operators must provision the DB role passwords (SQL printed by make-secret) before a prod install.
- Tests: `JobRunLockTests` (Postgres, A4lk); CI kind-deploy lint step asserts the prod render fails without the DB Secret, carries probes,
  renders no `_dev` password, and renders PDB/HPA only when asked.
