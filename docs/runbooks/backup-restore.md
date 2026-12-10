# Runbook — backup, restore and disaster recovery (ADR-0086, audit C1)

Scope: the data that cannot be rebuilt — the 14 service PostgreSQL databases (ledger, orders, identity, catalog, …),
their roles, and the attachment object store. Everything else is derived or disposable (see "What is not backed up").

## Targets — and what is actually implemented

| | Target | Implemented today |
|---|---|---|
| **RPO** (data you can lose) | 24 h now; minutes once WAL archiving exists | **24 h**: daily logical full backup (`scripts/db-backup.sh`, Helm CronJob when `backup.enabled`). Nothing captures changes between two dumps. |
| **RTO** (time to be back) | 1 h for the current data size | Restore is scripted (`scripts/db-restore.sh`) and drilled on every `e2e-verify.sh` run (A9, ~25 s on a tiny dataset). Expect roughly: dump size / 50–100 MB/s + migrations/boot (~5 min). **Not yet measured on production-sized data** — time your first real drill and write the number here. |
| **PITR** (restore to a moment) | Future option | **Not implemented.** Needs continuous WAL archiving (pgBackRest / WAL-G / a managed Postgres with PITR). The recommended production path is a managed Postgres service with PITR on; the logical dumps below stay as the portable, vendor-independent second copy. |

Honest limits: the in-cluster Postgres (`postgres.deploy=true`) is a single pod on an `emptyDir` — dev/kind only. Do not run
production on it; use `postgres.externalHost` (managed Postgres) and point `backup.postgres.host` at it. Off-site copies
are your responsibility: a backup on the same disk/volume as the database is not a backup (`backup.target=s3`, or copy
the directory off the machine).

## Back up

```bash
scripts/db-backup.sh                       # all service DBs -> backups/<UTC stamp>/   (keeps the newest 7)
scripts/db-backup.sh --out /mnt/offsite --keep 14
scripts/db-backup.sh --objects /path/to/object-store      # also archive an attachments dir (repeatable)
```

Works against the bare-run infra and the containerized DB stack alike: both name the container `3commerce-postgres`, and the
script runs `pg_dump`/`pg_dumpall` *inside* it with `docker exec` (no local Postgres client). `--container NAME`
targets another container; `--direct` runs `pg_dump` from PATH against `$PGHOST/$PGPORT/$PGUSER/$PGPASSWORD` (managed
Postgres, or the CronJob).

What lands in `backups/<stamp>/` (git-ignored — `backups/` is never committed):

| File | Content |
|---|---|
| `<db>.dump` | `pg_dump -Fc`, one per database in `infra/postgres/init-databases.sql` (the list is derived, not hard-coded) |
| `globals.sql` | `pg_dumpall --globals-only`: the per-service login roles and their attributes (ADR-0008) |
| `objects-N.tgz` | optional object-store archives |
| `manifest.tsv` | database, file, bytes, sha256, owner role, EF migration head (`public.__EFMigrationsHistory`) |
| `manifest.env` | git SHA, UTC time, Postgres version, source |
| `SHA256SUMS` | checksum of everything above |

**The dump contains role password hashes and all customer data — treat the directory as production secrets**
(encrypted volume / bucket with encryption + restricted access).

### Scheduled (Helm)

```bash
helm upgrade --install 3commerce deploy/helm/3commerce -f deploy/helm/3commerce/values-prod.yaml \
  --set backup.enabled=true --set backup.target=s3 \
  --set backup.s3.endpoint=https://s3.example.com --set backup.s3.bucket=3commerce-backups \
  --set backup.s3.secretName=backup-s3 --set backup.postgres.passwordSecret=postgres-admin
kubectl create secret generic backup-s3 --from-literal=AWS_ACCESS_KEY_ID=… --from-literal=AWS_SECRET_ACCESS_KEY=…
kubectl create job --from=cronjob/db-backup db-backup-manual     # run one now
```

`target=s3` speaks only the S3 protocol (`--endpoint-url`), so AWS S3, MinIO, Cloudflare R2, Ceph or GCS-interop all work; empty
`endpoint` = AWS. Set a **bucket lifecycle rule** for retention (the CronJob only prunes the PVC target). `target=pvc`
writes to the `db-backups` PVC (or `backup.pvc.existingClaim`) and keeps `backup.keep` directories. The schedule is
`backup.schedule` (default 02:17 UTC). A failed Job shows up as a failed `db-backup-*` pod/Job — alert on it.

## Restore

The stack must be **stopped** (`scripts/dev-down.sh`; on Helm scale the app Deployments to 0). The script refuses to run while
any service/gateway port answers, unless `--force`.

```bash
scripts/db-restore.sh backups/20261210T021700Z              # every database in the manifest (asks to confirm)
scripts/db-restore.sh backups/<stamp> payments_db --yes     # one database
scripts/db-restore.sh backups/<stamp> --with-objects        # + unpack attachments to where they were taken from
scripts/db-restore.sh backups/<stamp> --direct              # managed Postgres via PGHOST/PGUSER/PGPASSWORD
```

What it does, in order: verifies `SHA256SUMS` (a mismatch aborts before anything changes) → refuses if services are up →
re-applies roles from `globals.sql` (existing roles are kept, attributes re-applied) → for each database `DROP … WITH (FORCE)`,
`CREATE DATABASE … OWNER <service role>`, then `pg_restore` **as superuser without `--no-owner`**, so every table/sequence
comes back owned by its service role, with its GRANTs, `ENABLE`+`FORCE ROW LEVEL SECURITY` flags and policies intact (the
service logins are non-superusers under FORCE RLS — ADR-0022/0024; a restore owned by `postgres` would break every
tenant-scoped write). Extensions (`pg_trgm`, `citext`) come back with the dump.

Then bring the stack up (`scripts/dev-up.sh --with-frontends`, or scale the Deployments back). Migrations are already at the
backed-up head; if the running build is newer, the migrator applies the rest.

### Restore into a different/new server

Start Postgres (any version ≥ the dump's, same major preferred), then run the same command with `--container` /
`--direct`; the roles are created from `globals.sql` first, so an empty server works (this is exactly what the drill does).

## Verify a restore

1. `scripts/doctor.sh` — infra up, every `/health/ready` green.
2. Migration heads match the manifest:
   `docker exec 3commerce-postgres psql -U postgres -d payments_db -Atc 'select "MigrationId" from public."__EFMigrationsHistory" order by 1 desc limit 1'` vs `manifest.tsv` column 6.
3. Row counts on the money/identity tables, before vs. after (record them in the backup ticket):
   `select count(*) from payments."JournalLines"`, `ordering."Orders"`, `identity."Users"` (names per EF schema).
4. **Ledger trial balance must be 0** (Σ debits = Σ credits):
   `docker exec 3commerce-postgres psql -U postgres -d payments_db -Atc 'select coalesce(sum("DebitMinor"),0)-coalesce(sum("CreditMinor"),0) from payments."JournalLines"'`
5. Ownership/RLS spot check: `\dt payments.*` shows owner `payments_svc`; `select relforcerowsecurity from pg_class where relname='JournalLines'` is `t`.
6. Log in to the storefront/admin, open an order and an attachment; run `scripts/e2e-verify.sh --live` against the restored stack when time allows.

## Restore drill

`scripts/backup-drill.sh` (also `e2e-verify.sh` check **A9**) is the automated drill: two throwaway Postgres containers,
a seeded source (real roles/DBs from `init-databases.sql`, a 200-row ledger, FORCE RLS, grants), backup → restore into an
**empty** server, then equality of row counts, trial balance 0, owners, grants, RLS policy, migration head; a corrupted
backup must be refused; retention must prune. It never touches the dev stack or its volumes.

Do a **manual drill quarterly** (and after changing the schema layout): restore the latest real backup into a scratch
container (`docker run -d --name drill -e POSTGRES_PASSWORD=x postgres:18`, then `db-restore.sh <dir> --container drill --force`), run
steps 2–5 above against it, record the elapsed time (your measured RTO), then `docker rm -f drill`. Never drill against the live
dev/prod server.

## Everything else

| Component | Backup? | Why / how to recover |
|---|---|---|
| **Valkey** | No | Never a source of truth (ADR-0044): session-introspection cache, rate-limit counters, dedupe fast path. Empty after a restart is correct; users may need to re-login if sessions were only cached (sessions live in Identity's DB). |
| **RabbitMQ** | No (optional definitions export) | Messages are transient by design; durability is the EF **transactional outbox** (rows in each service DB are republished after a restart) and idempotent consumers. After restoring DBs the outbox re-delivers unsent events. Queues/exchanges are re-created by MassTransit on boot, so a definitions export (`rabbitmqctl export_definitions`) is a convenience only. |
| **Kafka** | No | Replayable event lane, derived from DB facts (ADR-0034); rebuilt by consumers/backfills. |
| **Attachment object store** | **Yes** | `LocalFileObjectStore` writes under `Storage:RootPath` (default `<service content root>/object-store`, i.e. `src/Services/{Catalog,Support}/Api/object-store` bare-run). `db-backup.sh` auto-includes those two dirs when they exist; for others pass `--objects DIR` or `BACKUP_OBJECTS=dir1:dir2`. In Helm, `objectStore.persistence.enabled` (on in `values-prod.yaml`, ADR-0088) puts Catalog's and Support's stores on PVCs `catalog-objects` / `support-objects` mounted at `/data/object-store` — back those up with CSI VolumeSnapshots (or `db-backup.sh --objects` from a pod mounting them); the C1 CronJob does not archive them. Launch alternative: a bucket-backed `IObjectStore` (not built). |
| **Observability data** (Loki/Tempo/Mimir/GlitchTip/Pyroscope) | No | Diagnostics, not records. Security-log retention (12 months) is the LGTM object store's responsibility. |
| **Secrets** (`3commerce-secrets`, signing keys) | Separately | Not in the DB dump. Keep the secret store's own backup; see `docs/ops/secrets.md`. Restoring DBs without the matching encryption/signing keys leaves encrypted columns (e.g. TOTP secrets, ADR-0085) unreadable. |

## Disaster-recovery sequence (database lost)

1. Declare the incident; stop writers (scale app Deployments to 0 / `dev-down.sh`).
2. Provision an empty Postgres (same major) and credentials; restore secrets.
3. Pick the newest backup whose checksums verify; `db-restore.sh <dir> --direct` (+ `--with-objects` for attachments).
4. Verify (section above), start the stack, watch `scripts/doctor.sh` and the outbox drain.
5. Reconcile the gap: anything after the backup (up to RPO) is gone from the DB — Stripe/provider dashboards and the order-confirmation emails are the external record; replay via `tools/order-confirmed-backfill` where an event was lost.
