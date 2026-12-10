# 0086 — Backups are scripted, checksummed and drilled; restore preserves per-service ownership and RLS

Status: Accepted — implemented
Area: ops / deploy / Postgres
Decided: audit 2026-12-03 remediation, work package C1 (ops finding 1)
Touches: [0008](./0008-database-per-service-single-postgres.md) (per-service roles/DBs), [0022](./0022-named-schema-per-service.md) (named schemas), [0024](./0024-tenant-isolation-postgres-rls.md) (FORCE RLS, non-superuser roles)

## Context

Nothing in the repo could back up or restore the 14 service databases (a single in-cluster Postgres is on `emptyDir`; the Payments
ledger is the source of truth for money). No runbook, no script, no Helm job, no drill.

## Decision

- `scripts/db-backup.sh`: `pg_dump -Fc` per database (list derived from `infra/postgres/init-databases.sql`) + `pg_dumpall --globals-only`
  + optional object-store tarballs, into a UTC-timestamped directory with a manifest (size, sha256, owner role, EF migration head, git SHA)
  and `SHA256SUMS`; keeps the newest N. Runs through `docker exec` (no local client) or `--direct` (PG env vars; managed Postgres, CronJob).
- `scripts/db-restore.sh`: verifies checksums first, refuses while services answer on their ports (unless `--force`), re-applies roles,
  recreates each database owned by its service role and restores **as superuser without `--no-owner`** so ownership, GRANTs and
  ENABLE/FORCE RLS come back exactly (non-superuser service logins under FORCE RLS would otherwise fail every write).
- Helm: `backup.enabled` (off) renders a CronJob: initContainer runs the same script (copied to `files/`, pinned equal by A9), then uploads to
  any S3-compatible endpoint (`aws s3 --endpoint-url`, no vendor API) or keeps a PVC. Retention: `backup.keep` (PVC) / bucket lifecycle (S3).
- `scripts/backup-drill.sh` (e2e-verify A9): backup a seeded throwaway server and restore into an empty one; compares counts, trial balance,
  owners, grants, RLS, migration head; corrupt backups must be refused. CI kubeconform also renders both backup targets.
- RPO 24 h / RTO ~1 h are the stated targets; PITR/WAL archiving is the documented future option (managed Postgres recommended).

## Consequences

- Daily logical dumps are portable and easy, but have a 24 h RPO and dump/restore time grows with data size; PITR remains open work.
- Backup directories contain secrets (role hashes, PII) — encrypt and restrict; `backups/` is git-ignored.
- Known gap recorded in the runbook: the container/Helm object store is not on a volume, so attachments there are not durable until a PVC/bucket store is wired.
