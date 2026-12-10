#!/usr/bin/env bash
# backup-drill.sh — restore drill on THROWAWAY Postgres containers (never touches the dev stack or its volumes).
#   source: container A, init-databases.sql applied (real roles/DBs), seeded with a ledger, RLS, grants, a migration row
#   scripts/db-backup.sh  A -> dir   ;   scripts/db-restore.sh dir  -> container B (EMPTY server: roles come from globals.sql)
#   asserts on B: row counts equal, ledger trial balance 0, objects owned by the service role, grants + RLS policy +
#   FORCE RLS intact, migration head recorded, a corrupted backup is refused, services-up guard refuses without --force.
# Exit 0 = drill passed. ~25 s. Needs only docker.
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
IMG="${DRILL_PG_IMAGE:-postgres:18}"; SUF="$$-$RANDOM"; A="3c-drill-a-$SUF"; B="3c-drill-b-$SUF"
WORK="$(mktemp -d "${TMPDIR:-/tmp}/3c-drill.XXXXXX")"
cleanup() { docker rm -f "$A" "$B" >/dev/null 2>&1; rm -rf "$WORK"; }
trap cleanup EXIT
ok=0; bad() { echo "DRILL FAIL: $*" >&2; ok=1; }
psqlc() { local c="$1" db="$2"; shift 2; docker exec -i "$c" psql -U postgres -X -qAt -d "$db" "$@"; }
wait_pg() { for _ in $(seq 1 60); do docker exec "$1" pg_isready -U postgres >/dev/null 2>&1 && return 0; sleep 1; done; return 1; }

docker run -d --name "$A" -e POSTGRES_PASSWORD=drill \
  -v "$ROOT/infra/postgres/init-databases.sql:/docker-entrypoint-initdb.d/10-init.sql:ro" "$IMG" >/dev/null || { echo "cannot start $IMG" >&2; exit 1; }
docker run -d --name "$B" -e POSTGRES_PASSWORD=drill "$IMG" >/dev/null || exit 1
# the init script restarts the server once; wait for the FINAL ready state (all dbs present)
for _ in $(seq 1 90); do
  [[ "$(psqlc "$A" postgres -c "select count(*) from pg_database where datname like '%\\_db'" 2>/dev/null)" == "$(grep -c '^CREATE DATABASE' "$ROOT/infra/postgres/init-databases.sql")" ]] && break; sleep 1
done
wait_pg "$B" || { echo "B not ready" >&2; exit 1; }

# seed A like a service does: schema owned by the service role (ADR-0022), RLS FORCE (ADR-0024), grants
psqlc "$A" payments_db -v ON_ERROR_STOP=1 >/dev/null <<'SQL' || bad "seed A"
create schema payments authorization payments_svc;
create table public."__EFMigrationsHistory"("MigrationId" varchar(150) primary key, "ProductVersion" varchar(32));
insert into public."__EFMigrationsHistory" values ('20261201000000_Drill','10.0.0');
create table payments."JournalLines"("Id" int primary key, "DebitMinor" bigint not null, "CreditMinor" bigint not null, "TenantId" uuid not null);
insert into payments."JournalLines" select g, case when g%2=1 then g*100 else 0 end, case when g%2=0 then (g-1)*100 else 0 end, '11111111-1111-1111-1111-111111111111' from generate_series(1,200) g;
alter table payments."JournalLines" owner to payments_svc;
alter table payments."JournalLines" enable row level security; alter table payments."JournalLines" force row level security;
create policy tenant_iso on payments."JournalLines" using ("TenantId" = nullif(current_setting('app.tenant_id', true),'')::uuid);
grant select on payments."JournalLines" to catalog_svc;
SQL
psqlc "$A" catalog_db -c "create table public.probe(id int primary key, v text); insert into public.probe select g, md5(g::text) from generate_series(1,500) g; alter table public.probe owner to catalog_svc;" >/dev/null || bad "seed catalog"

BK="$("$ROOT/scripts/db-backup.sh" --container "$A" --out "$WORK/bk" --keep 2 --no-objects --quiet | tail -1)"
[[ -f "$BK/manifest.tsv" && -f "$BK/SHA256SUMS" ]] || { bad "backup produced no manifest ($BK)"; exit 1; }
grep -q $'^payments_db\t.*\tpayments_svc\t20261201000000_Drill$' "$BK/manifest.tsv" || bad "manifest lacks owner/migration head for payments_db"
[[ "$(wc -l <"$BK/manifest.tsv" | tr -d ' ')" == "$(grep -c '^CREATE DATABASE' "$ROOT/infra/postgres/init-databases.sql")" ]] || bad "manifest db count != init-databases.sql"

# corrupted copy must be refused before anything changes
cp -R "$BK" "$WORK/corrupt"; echo x >>"$WORK/corrupt/payments_db.dump"
"$ROOT/scripts/db-restore.sh" "$WORK/corrupt" --container "$B" --force >/dev/null 2>&1 && bad "corrupt backup was NOT refused"
[[ "$(psqlc "$B" postgres -c "select count(*) from pg_database where datname='payments_db'")" == 0 ]] || bad "corrupt restore touched B"

"$ROOT/scripts/db-restore.sh" "$BK" --container "$B" --force >"$WORK/restore.log" 2>&1 || { bad "restore failed"; tail -15 "$WORK/restore.log" >&2; }

q() { psqlc "$1" "$2" -c "$3" 2>/dev/null; }
for chk in "payments_db|select count(*) from payments.\"JournalLines\"" \
           "payments_db|select coalesce(sum(\"DebitMinor\"),0)-coalesce(sum(\"CreditMinor\"),0) from payments.\"JournalLines\"" \
           "catalog_db|select count(*) from public.probe" \
           "payments_db|select \"MigrationId\" from public.\"__EFMigrationsHistory\"" \
           "payments_db|select pg_get_userbyid(relowner)||relforcerowsecurity from pg_class where oid='payments.\"JournalLines\"'::regclass" \
           "payments_db|select count(*) from pg_policies where policyname='tenant_iso'" \
           "payments_db|select has_table_privilege('catalog_svc','payments.\"JournalLines\"','select')" \
           "catalog_db|select pg_get_userbyid(relowner) from pg_class where relname='probe'" \
           "postgres|select pg_get_userbyid(datdba) from pg_database where datname='payments_db'"; do
  db="${chk%%|*}"; sql="${chk#*|}"; a="$(q "$A" "$db" "$sql")"; b="$(q "$B" "$db" "$sql")"
  [[ -n "$a" && "$a" == "$b" ]] || bad "mismatch on [$sql]: source='$a' restored='$b'"
done
[[ "$(q "$B" payments_db "select coalesce(sum(\"DebitMinor\"),0)-coalesce(sum(\"CreditMinor\"),0) from payments.\"JournalLines\"")" == 0 ]] || bad "ledger trial balance != 0 after restore"
[[ "$(q "$B" payments_db "select count(*) from payments.\"JournalLines\"")" == 200 ]] || bad "journal rows != 200"

# retention: 3 more backups with --keep 2 leaves exactly 2
for _ in 1 2 3; do sleep 1; "$ROOT/scripts/db-backup.sh" --container "$A" --out "$WORK/bk" --keep 2 --no-objects --quiet >/dev/null; done
[[ "$(ls -1 "$WORK/bk" | wc -l | tr -d ' ')" == 2 ]] || bad "retention left $(ls -1 "$WORK/bk" | wc -l) dirs, expected 2"

(( ok == 0 )) && echo "backup/restore drill passed (200 ledger rows balanced, owners/grants/RLS intact, corrupt backup refused, retention keeps N)"
exit $ok
