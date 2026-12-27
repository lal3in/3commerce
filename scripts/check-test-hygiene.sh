#!/usr/bin/env bash
#
# check-test-hygiene.sh — generated, drift-proof checks on the test suites (audit E15, E18).
#
#   1. TEST INVENTORY. scripts/e2e-verify.sh's COVERAGE CHECKLIST ends with a GENERATED block naming every C# test class
#      (every *Tests.cs, grouped by test project and the e2e-verify stage that runs it) and every Playwright spec. It is
#      written by this script, never by hand: add, remove or rename a test, run `scripts/check-test-hygiene.sh --write`,
#      and commit the result. `--check` (the default) fails when the block is stale, naming what is missing or gone.
#      The hand-written A*/L* lines above it still describe WHAT each feature's tests pin; the block guarantees nothing
#      is left out of the list.
#   2. NO FIXED SLEEPS in the Playwright specs: a `waitForTimeout(` must carry `// e2e-sleep-ok: <reason>` on its line
#      (an observation window for something that must NOT happen, or a known server-side TTL). Wait for a condition
#      instead — e2e-support/settle.ts, adminLoaded() in e2e-admin/helpers.ts, expect.poll / toPass.
#   3. NO SYNCHRONOUS MassTransit harness lists (audit E18): `<harness>.Consumed|Published|Sent.Select<T>(…)` enumerates
#      while holding the list's lock and, when the harness's inactivity cancel fires mid-enumeration, waits for that
#      cancel callback, which itself waits for the lock — a deadlock that hung a unit-lane run for 20 minutes. Use the
#      async API: `await ….SelectAsync<T>(…).Count()/.First()/.ToListAsync()`, or `await ….Any<T>(…)`.
#
# Run by the unit lane (tests/3commerce.IntegrationTests TestHygieneTests, so CI's build-test enforces it) and by
# e2e-verify stage A3zz26.
#
# Usage: scripts/check-test-hygiene.sh [--check|--write]
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
VERIFY="$ROOT/scripts/e2e-verify.sh"
BEGIN='#   BEGIN GENERATED TEST INVENTORY'
END='#   END GENERATED TEST INVENTORY'
mode="${1:---check}"

# The names of a test project's classes (one *Tests.cs file = one class), sorted, wrapped onto "#       " lines.
wrap() {
  awk 'BEGIN { line = "#      " }
       { if (length(line) + length($0) + 1 > 118) { print line; line = "#      " } line = line " " $0 }
       END { if (line != "#      ") print line }'
}

inventory() {
  echo "$BEGIN (scripts/check-test-hygiene.sh --write — never edit by hand)"
  local dirs
  dirs="$(cd "$ROOT" && find src tests tools -name '*Tests.cs' -not -path '*/bin/*' -not -path '*/obj/*' -not -path '*/node_modules/*' \
    | sed -E 's#/[^/]+\.cs$##' | LC_ALL=C sort -u)"
  local d
  for d in $dirs; do
    local stage="A3 unit lane"
    case "$d" in
      tests/3commerce.IntegrationTests*) stage="A3 unit lane + A4–A6 integration (Category=Integration)" ;;
    esac
    echo "#   $d — $stage:"
    (cd "$ROOT/$d" && ls -1 ./*Tests.cs | sed -E 's#^\./##; s#\.cs$##' | LC_ALL=C sort) | wrap
  done
  local p
  for p in e2e e2e-admin e2e-supplier; do
    echo "#   src/Storefront/$p — L20 Playwright (project $(case $p in e2e) echo storefront ;; e2e-admin) echo admin ;; *) echo supplier ;; esac)):"
    (cd "$ROOT/src/Storefront/$p" && find . -name '*.spec.ts' | sed -E 's#^\./##' | LC_ALL=C sort) | wrap
  done
  echo "$END"
}

current_block() { awk -v b="$BEGIN" -v e="$END" 'index($0, b) == 1 { on = 1 } on { print } index($0, e) == 1 { on = 0 }' "$VERIFY"; }

status=0
expected="$(inventory)"
case "$mode" in
  --write)
    tmp="$(mktemp)"
    if grep -q "^$BEGIN" "$VERIFY"; then
      awk -v b="$BEGIN" -v e="$END" -v f=<(printf '%s\n' "$expected") \
        'index($0, b) == 1 { while ((getline l < f) > 0) print l; skip = 1; next } skip && index($0, e) == 1 { skip = 0; next } !skip { print }' \
        "$VERIFY" >"$tmp"
    else
      # First write: just before the line that closes the COVERAGE CHECKLIST (the second ─── rule).
      awk -v f=<(printf '%s\n' "$expected") \
        '/^# ─{20,}/ { rules++; if (rules == 2) { while ((getline l < f) > 0) print l } } { print }' "$VERIFY" >"$tmp"
    fi
    cat "$tmp" >"$VERIFY" && rm -f "$tmp"
    echo "test inventory written to scripts/e2e-verify.sh"
    ;;
  --check)
    if [ "$(current_block)" != "$expected" ]; then
      echo "scripts/e2e-verify.sh's generated test inventory is stale — run: scripts/check-test-hygiene.sh --write" >&2
      diff <(current_block) <(printf '%s\n' "$expected") | grep '^[<>]' | head -40 >&2 || true
      status=1
    fi
    ;;
  *) echo "usage: $0 [--check|--write]" >&2; exit 2 ;;
esac

sleeps="$(cd "$ROOT/src/Storefront" && grep -rn 'waitForTimeout(' e2e e2e-admin e2e-supplier --include='*.ts' | grep -v 'e2e-sleep-ok:' || true)"
if [ -n "$sleeps" ]; then
  echo "Fixed sleeps in Playwright specs — wait for a condition, or annotate a real observation window with // e2e-sleep-ok: <reason>:" >&2
  echo "$sleeps" >&2
  status=1
fi

syncharness="$(cd "$ROOT" && grep -rnE '\.(Consumed|Published|Sent)\.Select<' src tests --include='*.cs' | grep -v '/bin/\|/obj/' | grep -v '^\S*:[0-9]*:\s*//' || true)"
if [ -n "$syncharness" ]; then
  echo "Synchronous MassTransit harness reads (they can deadlock) — use SelectAsync<T>(…) / Any<T>(…):" >&2
  echo "$syncharness" >&2
  status=1
fi

exit "$status"
