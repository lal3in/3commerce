#!/usr/bin/env bash
# db-restore.sh — restore a db-backup.sh directory into a STOPPED stack.
#
#   scripts/db-restore.sh <backup-dir> [db ...] [--container NAME] [--direct] [--force] [--with-objects] [--yes]
#
# Order of work: (1) verify SHA256SUMS (nothing is touched on a mismatch) (2) refuse if any service/gateway answers
# on its port (scripts/lib/services.sh) unless --force (3) re-apply roles from globals.sql (existing roles are left
# alone; passwords/attributes are re-applied) (4) per database: DROP ... WITH (FORCE), CREATE DATABASE owned by the
# service login recorded in the manifest (ADR-0008), pg_restore AS SUPERUSER WITHOUT --no-owner, so every object
# comes back owned by its service role and the GRANTs / RLS policies / FORCE RLS flags (ADR-0022/0024) in the
# dump are reapplied exactly. No db args = every database in the manifest. --with-objects also unpacks the
# object-store archives back to the directories they were taken from.
# DESTRUCTIVE for the named databases: it asks for confirmation unless --yes (or --force, which implies it).
# Test restores against a scratch container (--container) — scripts/e2e-verify.sh A9 does exactly that.
set -uo pipefail
ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONTAINER="${PG_CONTAINER:-3commerce-postgres}"; PGUSER="${PGUSER:-postgres}"
DIRECT=0; FORCE=0; WITH_OBJECTS=0; YES=0; DIR=""; ONLY=()
while (( $# )); do
  case "$1" in
    --container) CONTAINER="$2"; shift 2;;
    --direct) DIRECT=1; shift;;
    --force) FORCE=1; YES=1; shift;;
    --yes) YES=1; shift;;
    --with-objects) WITH_OBJECTS=1; shift;;
    -h|--help) sed -n '2,16p' "$0"; exit 0;;
    -*) echo "unknown arg: $1" >&2; exit 2;;
    *) if [[ -z "$DIR" ]]; then DIR="$1"; else ONLY+=("$1"); fi; shift;;
  esac
done
[[ -d "$DIR" && -f "$DIR/manifest.tsv" ]] || { echo "usage: db-restore.sh <backup-dir> [db...]  (dir must hold manifest.tsv)" >&2; exit 2; }
sha256() { if command -v sha256sum >/dev/null; then sha256sum "$1" | cut -d' ' -f1; else shasum -a 256 "$1" | cut -d' ' -f1; fi; }
if (( DIRECT )); then RUN=(); else RUN=(docker exec -i "$CONTAINER"); fi
pg() { ${RUN[@]+"${RUN[@]}"} "$@"; }
die() { echo "RESTORE ABORTED: $*" >&2; exit 1; }

# (1) checksums first
[[ -f "$DIR/SHA256SUMS" ]] || die "no SHA256SUMS in $DIR"
bad=0
while read -r sum f; do
  [[ -f "$DIR/$f" ]] || { echo "  MISSING $f" >&2; bad=1; continue; }
  [[ "$(sha256 "$DIR/$f")" == "$sum" ]] || { echo "  CHECKSUM MISMATCH $f" >&2; bad=1; }
done <"$DIR/SHA256SUMS"
(( bad == 0 )) || die "backup failed checksum verification — nothing was changed"
echo "checksums ok ($(wc -l <"$DIR/SHA256SUMS" | tr -d ' ') files)"

# (2) stack must be stopped
if (( ! FORCE )); then
  # shellcheck disable=SC1091
  source "$ROOT/scripts/lib/services.sh" 2>/dev/null || true
  up=()
  for e in ${SERVICES[@]+"${SERVICES[@]}"} ${EDGE[@]+"${EDGE[@]}"}; do
    port="${e##*:}"; [[ "$port" =~ ^[0-9]+$ ]] || continue
    curl -s -o /dev/null --max-time 1 "http://localhost:$port/health/live" && up+=("${e%%:*}:$port")
  done
  (( ${#up[@]} == 0 )) || die "services are running (${up[*]}). Stop the stack first (scripts/dev-down.sh) or pass --force."
fi
pg psql -U "$PGUSER" -X -qAt -c 'select 1' >/dev/null 2>&1 || die "cannot reach Postgres (container $CONTAINER / PGHOST)"

# selection
want=(); while IFS=$'\t' read -r name file bytes sum owner head; do
  [[ "$name" == objects ]] && continue
  if (( ${#ONLY[@]} == 0 )); then want+=("$name")
  else for o in "${ONLY[@]}"; do [[ "$o" == "$name" ]] && want+=("$name"); done; fi
done <"$DIR/manifest.tsv"
(( ${#want[@]} > 0 )) || die "no matching databases in manifest"
if (( ! YES )); then
  echo "About to DROP and restore: ${want[*]}"; read -r -p "type 'restore' to continue: " a; [[ "$a" == restore ]] || die "not confirmed"
fi

# (3) roles
out="$(pg psql -U "$PGUSER" -X -q -v ON_ERROR_STOP=0 <"$DIR/globals.sql" 2>&1 | grep -E 'ERROR' | grep -v 'already exists' || true)"
[[ -z "$out" ]] || echo "  globals notes: $out" >&2
echo "roles applied"

# (4) databases
fails=0
while IFS=$'\t' read -r name file bytes sum owner head; do
  [[ "$name" == objects ]] && continue
  keep=0; for w in "${want[@]}"; do [[ "$w" == "$name" ]] && keep=1; done; (( keep )) || continue
  pg psql -U "$PGUSER" -X -qAt -d postgres -v ON_ERROR_STOP=1 \
    -c "DROP DATABASE IF EXISTS \"$name\" WITH (FORCE)" -c "CREATE DATABASE \"$name\" OWNER \"$owner\"" </dev/null >/dev/null || { echo "  FAILED create $name" >&2; fails=$((fails+1)); continue; }
  if pg pg_restore -U "$PGUSER" -d "$name" --exit-on-error <"$DIR/$file" 2>"${TMPDIR:-/tmp}/db-restore-$name.err"; then
    echo "  restored $name (owner $owner, head $head)"; rm -f "${TMPDIR:-/tmp}/db-restore-$name.err"
  else
    echo "  FAILED pg_restore $name:" >&2; head -5 "${TMPDIR:-/tmp}/db-restore-$name.err" >&2; fails=$((fails+1))
  fi
done <"$DIR/manifest.tsv"

# objects
if (( WITH_OBJECTS )); then
  while IFS=$'\t' read -r name file bytes sum orig head; do
    [[ "$name" == objects ]] || continue
    mkdir -p "$orig" && tar -C "$orig" -xzf "$DIR/$file" && echo "  restored objects -> $orig" || fails=$((fails+1))
  done <"$DIR/manifest.tsv"
fi
(( fails == 0 )) || die "$fails step(s) failed"
echo "restore complete. Next: scripts/dev-up.sh (or helm upgrade), then scripts/doctor.sh and the verification in docs/runbooks/backup-restore.md"
