#!/usr/bin/env bash
# db-backup.sh — logical backup of EVERY service database (+ roles, + optional object-store dirs).
#
#   scripts/db-backup.sh [--out DIR] [--keep N] [--container NAME] [--direct] [--objects DIR]... [--quiet]
#
# One timestamped directory per run:  <out>/<UTC yyyymmddThhmmssZ>/
#   <db>.dump         pg_dump -Fc of each database in infra/postgres/init-databases.sql (custom format, compressed)
#   globals.sql       pg_dumpall --globals-only (roles + their passwords/attributes; per-service logins, ADR-0008)
#   objects-<n>.tgz   each --objects dir (attachment object store, LocalFileObjectStore) — optional
#   manifest.tsv      per database: name, file, bytes, sha256, owner, migration head (public.__EFMigrationsHistory)
#   manifest.env      git SHA, UTC timestamp, postgres server version, host
#   SHA256SUMS        checksum of every file above (db-restore.sh verifies it before touching anything)
#
# Where it runs (no local pg client needed):
#   default   `docker exec` into the Postgres container (3commerce-postgres — bare-run docker-compose.infra.yml AND the
#             containerized docker-compose.db.yml use the same name). Override: --container / PG_CONTAINER.
#   --direct  run pg_dump/psql from PATH against $PGHOST/$PGPORT/$PGUSER/$PGPASSWORD (the Helm CronJob uses this).
# Retention: after a SUCCESSFUL run only, keep the newest N timestamped directories under --out (default 7;
# BACKUP_KEEP / --keep; 0 = keep everything).
# Never modifies the database. Exit 0 = backup complete and checksummed; non-zero = partial dir is removed.
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
INIT_SQL="${INIT_SQL:-$ROOT/infra/postgres/init-databases.sql}"
[[ -f "$INIT_SQL" ]] || INIT_SQL="$(dirname "${BASH_SOURCE[0]}")/init-databases.sql"   # chart layout (ConfigMap mount)

OUT="${BACKUP_DIR:-$ROOT/backups}"; KEEP="${BACKUP_KEEP:-7}"; CONTAINER="${PG_CONTAINER:-3commerce-postgres}"
PGUSER="${PGUSER:-postgres}"; DIRECT=0; QUIET=0; OBJECTS=()
if [[ -n "${BACKUP_OBJECTS:-}" ]]; then IFS=':' read -r -a OBJECTS <<<"$BACKUP_OBJECTS"
else
  for d in "$ROOT/src/Services/Catalog/Api/object-store" "$ROOT/src/Services/Support/Api/object-store"; do
    [[ -d "$d" ]] && OBJECTS+=("$d")
  done
fi
while (( $# )); do
  case "$1" in
    --out) OUT="$2"; shift 2;;
    --keep) KEEP="$2"; shift 2;;
    --container) CONTAINER="$2"; shift 2;;
    --direct) DIRECT=1; shift;;
    --objects) OBJECTS+=("$2"); shift 2;;
    --no-objects) OBJECTS=(); shift;;
    --quiet) QUIET=1; shift;;
    -h|--help) sed -n '2,25p' "$0"; exit 0;;
    *) echo "unknown arg: $1" >&2; exit 2;;
  esac
done

say() { (( QUIET )) || echo "$*"; }
sha256() { if command -v sha256sum >/dev/null; then sha256sum "$1" | cut -d' ' -f1; else shasum -a 256 "$1" | cut -d' ' -f1; fi; }
if (( DIRECT )); then RUN=(); else RUN=(docker exec -i "$CONTAINER"); fi
pg() { ${RUN[@]+"${RUN[@]}"} "$@"; }

# databases + owners come from the ONE source (same file e2e-verify L1 counts)
DBS=(); while IFS= read -r l; do DBS+=("$l"); done < <(sed -nE 's/^CREATE DATABASE[[:space:]]+([a-z_]+)[[:space:]].*/\1/p' "$INIT_SQL")
(( ${#DBS[@]} > 0 )) || { echo "no databases found in $INIT_SQL" >&2; exit 2; }

pg psql -U "$PGUSER" -X -qAt -c 'select 1' >/dev/null 2>&1 \
  || { echo "cannot reach Postgres ($( ((DIRECT)) && echo "PGHOST=${PGHOST:-unset}" || echo "container $CONTAINER" )). Is the infra up?" >&2; exit 1; }

STAMP="$(date -u +%Y%m%dT%H%M%SZ)"; DEST="$OUT/$STAMP"
mkdir -p "$DEST" || exit 1
fail() { echo "BACKUP FAILED: $*" >&2; rm -rf "$DEST"; exit 1; }

: >"$DEST/manifest.tsv"
for db in "${DBS[@]}"; do
  pg psql -U "$PGUSER" -X -qAt -d postgres -c "select 1 from pg_database where datname='$db'" | grep -q 1 \
    || fail "database $db does not exist"
  pg pg_dump -U "$PGUSER" -Fc -d "$db" >"$DEST/$db.dump" || fail "pg_dump $db"
  owner="$(pg psql -U "$PGUSER" -X -qAt -d postgres -c "select pg_get_userbyid(datdba) from pg_database where datname='$db'")"
  head_mig="$(pg psql -U "$PGUSER" -X -qAt -d "$db" -c 'select "MigrationId" from public."__EFMigrationsHistory" order by 1 desc limit 1' 2>/dev/null || true)"
  bytes="$(wc -c <"$DEST/$db.dump" | tr -d ' ')"
  printf '%s\t%s\t%s\t%s\t%s\t%s\n' "$db" "$db.dump" "$bytes" "$(sha256 "$DEST/$db.dump")" "$owner" "${head_mig:--}" >>"$DEST/manifest.tsv"
  say "  dumped $db ($bytes bytes, head ${head_mig:--})"
done
pg pg_dumpall -U "$PGUSER" --globals-only >"$DEST/globals.sql" || fail "pg_dumpall --globals-only"

n=0
for d in "${OBJECTS[@]+"${OBJECTS[@]}"}"; do
  [[ -d "$d" ]] || { say "  (skip missing objects dir $d)"; continue; }
  n=$((n+1)); f="objects-$n.tgz"
  tar -C "$d" -czf "$DEST/$f" . || fail "tar $d"
  printf 'objects\t%s\t%s\t%s\t%s\t-\n' "$f" "$(wc -c <"$DEST/$f" | tr -d ' ')" "$(sha256 "$DEST/$f")" "$d" >>"$DEST/manifest.tsv"
  say "  archived objects $d -> $f"
done

{
  echo "created_utc=$STAMP"
  echo "git_sha=$(git -C "$ROOT" rev-parse HEAD 2>/dev/null || echo "${GIT_SHA:-unknown}")"
  echo "postgres_version=$(pg psql -U "$PGUSER" -X -qAt -d postgres -c 'show server_version')"
  echo "source=$( ((DIRECT)) && echo "${PGHOST:-direct}" || echo "$CONTAINER" )"
} >"$DEST/manifest.env"

( cd "$DEST" && for f in *.dump globals.sql objects-*.tgz manifest.tsv manifest.env; do
    [[ -f "$f" ]] && printf '%s  %s\n' "$(sha256 "$f")" "$f"; done >SHA256SUMS ) || fail "checksums"
say "backup complete: $DEST ($(du -sh "$DEST" | cut -f1), ${#DBS[@]} databases)"

# retention — only after success, only dirs that look like ours
if [[ "$KEEP" =~ ^[0-9]+$ ]] && (( KEEP > 0 )); then
  old=(); while IFS= read -r d; do old+=("$d"); done < <(ls -1 "$OUT" | grep -E '^[0-9]{8}T[0-9]{6}Z$' | sort -r | tail -n +$((KEEP+1)))
  for d in "${old[@]+"${old[@]}"}"; do rm -rf "${OUT:?}/$d"; say "  pruned $d (keep $KEEP)"; done
fi
echo "$DEST"
