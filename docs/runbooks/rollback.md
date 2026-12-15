# Runbook — rolling a release back (ADR-0090, audit C4)

Rule of thumb: **code rolls back, data does not.** Images and config go back to the previous release in minutes; a database
that a newer release already migrated stays migrated. Whether the old code can run on the new schema is a property of the
migration, so the first question is always "did a migration run?" (see "Migrations" below).

## 0. Decide first

| Symptom | Do |
|---|---|
| New release is broken, no migration ran (or only additive ones) | Roll the images back (Helm / compose below) |
| Broken AND a migration dropped/renamed/retyped something the old code needs | Not a rollback — fix forward, or restore a backup (runbook `backup-restore.md`) and accept the data loss since it |
| Bad data was written by the new release | Roll back code, then repair data with a reviewed script; restore only if the damage is unrepairable |
| A required secret is missing/wrong | Fix the Secret and `rollout restart`; do not roll back the images (see "Secrets") |

## 1. Helm / Kubernetes

Releases are tagged by commit SHA (ADR-0064, 0088) and Helm keeps the history.

```bash
helm history 3commerce                          # revisions, with the image.tag of each in the values
helm rollback 3commerce <REVISION> --wait --timeout 10m   # previous revision: images, config and replica counts together
# or, redeploy a known-good SHA explicitly (also rolls the values forward to today's chart):
helm upgrade 3commerce deploy/helm/3commerce -f deploy/helm/3commerce/values-prod.yaml \
  --set image.tag=<previous-good-sha> --set postgres.externalHost=<host> --wait --timeout 10m
kubectl rollout status deploy/gateway && kubectl get pods
```

- `helm rollback` restores the *chart revision*. Secrets and PVCs are not part of a revision: a Secret changed since stays changed.
- The Deployments use `RollingUpdate` (maxSurge 1, maxUnavailable 0), so the previous pods are healthy while the rollback proceeds;
  the migrate init-container of the old image is a no-op when the schema is already ahead (EF applies only missing migrations).
- Scheduled jobs are single-flight by a Postgres advisory lock (ADR-0090), so the old/new overlap never double-fires one.
- A stuck rollout: `kubectl rollout undo deploy/<name>` reverts a single Deployment; `kubectl describe pod` shows probe failures
  (startup budget is 300 s over the bus wait, ADR-0061).
- Image digests: if you pinned `image.digests.<name>`, roll those back too (they win over the tag).

## 2. Compose / `launch.sh`

Compose builds from the checked-out source, so a rollback is a rebuild of the previous commit:

```bash
git switch --detach <previous-good-sha>          # never reset/force-push shared branches; this is a local checkout
scripts/build-images.sh                           # bounded builder, stamps GIT_SHA/VERSION (ADR-0064)
scripts/launch.sh --reuse --env prod              # --reuse keeps the Postgres volume; NEVER --fresh (it drops the data)
```

`launch.sh --env prod --reuse` **reuses** the saved key set in `deploy/.secrets.prod` (ES256 keypair, admin password,
client-IP, storefront-access and MFA keys; audit C5): sessions, enrolled MFA and signed links survive the rollback. Keep
that file (mode 600, git-ignored) — it is not in git, so `git switch` doesn't touch it — and back it up with the database:
without it the next launch mints a new set, every session ends and **Identity cannot open TOTP secrets sealed with the
lost `Mfa__SecretKey`** (everyone re-enrols MFA). A release that predates audit C5 has no such file and mints keys on
every run; launch it with the current `scripts/launch.sh` if you can, or plan for re-enrolment. Rotating is deliberate:
`scripts/rotate-secrets.sh --launch-env` (docs/ops/secrets.md). Bare-run dev: `git switch` + `scripts/run-all.sh stop && start`.

## 3. Git (ADR-0058)

`develop -> test -> main` are fast-forward only; there is no force-push and no rebase of a pushed branch.

1. Branch from `develop`: `git switch -c fix/revert-<thing> origin/develop`.
2. `git revert <merge-or-squash-sha>` (a squash PR is one commit; for a merge range use `-m 1`). Resolve, run the Definition of Done.
3. PR to `develop`, merge on green (`scripts/pr-merge-on-green.sh`), promote `develop -> test` (`scripts/promote.sh test`), and
   `test -> main` only with the owner's explicit OK (`promote.sh main --user-approved`).
4. If production is on fire and the revert needs time, roll the *deployment* back first (sections 1/2) and fix forward after.
   A hotfix takes the same path as any change.

## 4. Migrations are forward-only

EF migrations (ADR-0021/0022) only move forward; a release never runs a `Down`. Therefore **a release's migrations must be additive
and backwards compatible with the previous release** — the contract that makes a code rollback safe:

- add columns nullable/with defaults, add tables, add indexes; never drop/rename/retype a column or table the previous release
  reads in the same release (do it in two releases: stop using it, then drop it);
- a new NOT NULL needs a default; enums and contracts change additively (consumers of the old release must still work);
- named-schema rules (ADR-0022) and RLS (ADR-0024) apply: a new table without `EnableRowLevelSecurity` is a defect to roll *forward*.

Check where a database is (and what the running image expects):

```bash
# the applied head, per service DB (managed Postgres: psql -h <host> -U <admin>; compose: docker exec 3commerce-postgres psql -U postgres)
for db in identity catalog entity ordering payments fulfillment support marketing pricing audit workflow entitlement usage; do
  printf '%-12s ' "$db"; psql -h <host> -U postgres -d "${db}_db" -Atc \
    'select "MigrationId" from public."__EFMigrationsHistory" order by 1 desc limit 1'
done
# what a release contains: the migrator image carries every bundle
kubectl run mig --rm -it --image=<registry>/3commerce/migrator:<sha> --command -- ls /bundles
git ls-tree -r --name-only <sha> -- 'src/Services/*/Infrastructure/Migrations' | grep -v Designer | tail   # or compare heads with the manifest of a backup
```

If the head of any DB is **newer than the rollback target's last migration**:

1. Read that migration (`git show <sha>:src/Services/<svc>/Infrastructure/Migrations/<id>.cs`). Additive only -> the old code
   runs on it; proceed with the code rollback and leave the schema alone (do not hand-write `DROP`s).
2. Destructive or incompatible -> the old image will fail. Options, in order: fix forward with a corrective migration; or restore
   the pre-release backup (**RPO is the age of the last backup, 24 h by default — runbook `docs/runbooks/backup-restore.md`**;
   take a fresh `scripts/db-backup.sh` / `kubectl create job --from=cronjob/db-backup` BEFORE every release that carries a migration so
   the restore point is minutes old). Restore replays the schema AND loses every write since the dump, including money — reconcile
   payments against Stripe's dashboard (the ledger is the source of truth for money) before reopening checkout.

Never edit `__EFMigrationsHistory` by hand to "undo" a migration.

## 5. Secrets and config a release may require

Rolling the images back does not remove these, and rolling forward without them fails closed on purpose. Each is in
`deploy/helm/make-secret.sh` (the Secret `3commerce-secrets`) unless noted; the full table is `docs/ops/secrets.md`.

| Needed by | Key / setting | If missing |
|---|---|---|
| Catalog + Ordering (ADR-0083) | `StorefrontAccess__SigningKey` | password / preview-only stores never open (hidden stays hidden) |
| Identity (ADR-0085) | `Mfa__SecretKey` | **Identity does not start**; losing/changing it locks enrolled users out (rotate via `Mfa__PreviousSecretKeys`) |
| Admin (ADR-0084) | `Admin.allowedIPs` / `Admin__AllowedIPs` | **every admin request is refused** (fails closed); port-forward arrives from loopback |
| Gateway + storefront + portals (ADR-0081) | `ClientIp__SigningKey` (= storefront `CLIENT_IP_SIGNING_KEY`) | one shared rate-limit window per storefront server; logged at startup |
| Every service (ADR-0090) | `3commerce-db-passwords` (`make-secret.sh --db`) | the chart render **fails**; changed passwords need the matching `ALTER ROLE` first |
| postgres-exporter (ADR-0089) | Secret `postgres-exporter` (`pg_monitor` role) | the chart render fails with an external Postgres |

When rolling back to a release that predates a setting, the extra keys are simply ignored (all are optional env on the old pods).
When rolling *forward* over a gap, apply the Secret first, then `helm upgrade`.

## 6. Checklist

- [ ] State the symptom, the suspect release SHA and the last good SHA (`helm history`, `git log origin/main`).
- [ ] Migrations since the last good SHA? List them; additive-only? Heads checked per DB (section 4).
- [ ] If not additive: stop; choose fix-forward vs restore; take a fresh backup first.
- [ ] Take a backup (`db-backup`) if one is not minutes old.
- [ ] Roll the images back (`helm rollback` / SHA redeploy / compose rebuild); `--wait`.
- [ ] Pods Ready, no restarts: `kubectl get pods`, `scripts/doctor.sh` (bare-run) / `scripts/host-check.sh <target>`.
- [ ] Alerts quiet (ADR-0089: service down, outbox backlog, stuck checkouts, ledger imbalance); trial balance 0.
- [ ] A scripted smoke: sign in, add to cart, checkout in test mode, an admin refund (step-up MFA).
- [ ] Open the fix-forward revert PR (section 3) so `develop`/`test`/`main` converge on what runs; note the incident in the tracker.
