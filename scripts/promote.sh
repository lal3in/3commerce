#!/usr/bin/env bash
# promote.sh — fast-forward a release stage to the exact commit the previous stage tested (ADR-0058).
#
#   scripts/promote.sh test [--wait]                       # develop → test
#   scripts/promote.sh main --user-approved [--wait]       # test → main (production) — ONLY after the user said yes
#
# What it guarantees:
#   - fast-forward only: the target must be an ancestor of the source, so no new commit is ever
#     created during a promotion — what passed the earlier stage is byte-for-byte what moves on;
#   - every gate the target stage requires is green ON THAT COMMIT (check runs are per commit, so
#     the results travel with it; GitHub's branch rules re-check the same thing on push);
#   - production needs an explicit --user-approved: agents must ask the user before every release;
#   - it only talks to the remote (git push <sha>:refs/heads/<target>) — your working tree and
#     local branches are never touched.
#
# --wait: instead of refusing while gates are still queued/running (or not created yet — a just-pushed
#   commit's check runs can take a minute to appear), poll the latest run per gate on the source
#   commit until every gate has completed, printing one line each time the pending set changes.
#   Then the normal rules apply. After the wait the source tip and fast-forwardability are re-checked:
#   if origin/<source> moved, it refuses (re-run) — only the commit whose gates were checked is ever promoted.
#
# Gate semantics (ADR-0058 amendment, audit C5):
#   - a gate passes only with conclusion `success` (`neutral`, `cancelled`, `timed_out`, … are red);
#   - only check runs posted by GitHub Actions count (any app could post a check run with a gate's name);
#   - `skipped` is NOT green by itself. The heavy gates (browser-e2e, compose-smoke, kind-deploy) are
#     skipped when the `changes` filter sees no code change — a docs-only tip. Such a gate is accepted only
#     by walking first-parent history back from the tip: every commit on the way must have that gate
#     `skipped` AND `changes` = `success` (proof the skip came from the path filter, not a broken
#     `changes` job), until a commit where the gate ran and is `success` — the last code-touching commit,
#     whose code the tip still is. A run still going there is pending; a red one, a missing run, a failed
#     `changes`, or no ran-and-green commit within GATE_WALK_MAX (40) first-parent commits → refused.
#
# Network (scripts/lib/net.sh): every git fetch/push and gh call is bounded (NET_TIMEOUT 120 s for git,
#   GH_TIMEOUT 60 s for gh, process group killed on expiry) and retried NET_TRIES (3) times; SSH gets
#   ConnectTimeout/ServerAlive keepalives and BatchMode. A failed push is never blind-retried: the stage is
#   re-fetched first — already at the commit → done; moved elsewhere → refused.
#
# Env: DRY_RUN=1 prints what would be promoted and stops before the push (with --wait it still waits).
#      WAIT_TIMEOUT_MIN (default 60) · WAIT_INTERVAL seconds between polls (default 30) — --wait only.
#      GATE_WALK_MAX (40) · NET_TIMEOUT · GH_TIMEOUT · NET_TRIES · NET_BACKOFF (scripts/lib/net.sh).
# Exit: 0 promoted (or nothing to promote) · 1 refused (red gate, not ff, timeout, source moved, network) · 2 usage.
# bash 3.2 compatible (macOS /bin/bash): no associative arrays, no empty-array expansion under set -u.
set -euo pipefail

# shellcheck source=lib/net.sh
source "$(cd "$(dirname "$0")" && pwd)/lib/net.sh"
net_git_env

usage() { echo "usage: $0 test [--wait] | main --user-approved [--wait]   (env: DRY_RUN=1 WAIT_TIMEOUT_MIN=60 WAIT_INTERVAL=30)" >&2; exit 2; }
target="${1:-}"; shift || true
approved=0; wait=0
for a in "$@"; do
  case "$a" in
    --user-approved) approved=1 ;;
    --wait) wait=1 ;;
    *) usage ;;
  esac
done

case "$target" in
  test) source=develop ;;
  main) source=test
        (( approved )) || { echo "promote: production release needs --user-approved — ask the user first, every time." >&2; exit 1; } ;;
  *) usage ;;
esac

WAIT_TIMEOUT_MIN="${WAIT_TIMEOUT_MIN:-60}"
WAIT_INTERVAL="${WAIT_INTERVAL:-30}"
[[ "$WAIT_TIMEOUT_MIN" =~ ^[0-9]+$ ]] || { echo "promote: WAIT_TIMEOUT_MIN must be a whole number of minutes" >&2; usage; }
[[ "$WAIT_INTERVAL" =~ ^[1-9][0-9]*$ ]] || { echo "promote: WAIT_INTERVAL must be a positive number of seconds" >&2; usage; }
GATE_WALK_MAX="${GATE_WALK_MAX:-40}"
[[ "$GATE_WALK_MAX" =~ ^[1-9][0-9]*$ ]] || { echo "promote: GATE_WALK_MAX must be a positive number of commits" >&2; usage; }

# Gates required on the commit before it may enter each stage (keep in sync with the GitHub rulesets).
REQUIRED="changes build-test integration browser-e2e compose-smoke kind-deploy"

fetch_stages() {
  net_retry "promote: git fetch origin $source $target" git fetch -q origin "$source" "$target" \
    || { echo "promote: REFUSED — couldn't fetch origin/$source and origin/$target (network). Nothing was pushed; re-run." >&2; exit 1; }
}
fetch_stages
src_sha="$(git rev-parse "origin/$source")"
dst_sha="$(git rev-parse "origin/$target")"

# Fast-forward check (exit 0 if nothing to do, exit 1 if impossible). Run before and after any wait.
check_ff() {
  if [[ "$src_sha" == "$dst_sha" ]]; then
    echo "promote: $target is already at $source (${src_sha:0:7}) — nothing to promote."; exit 0
  fi
  if ! git merge-base --is-ancestor "$dst_sha" "$src_sha"; then
    echo "promote: REFUSED — $target (${dst_sha:0:7}) is not an ancestor of $source (${src_sha:0:7})." >&2
    echo "         $target has commits $source doesn't; a fast-forward is impossible. Investigate — never force-push a stage." >&2
    exit 1
  fi
}
check_ff

repo="$(gh_retry repo view --json nameWithOwner -q .nameWithOwner)" \
  || { echo "promote: REFUSED — couldn't read the repository from gh (network/auth)." >&2; exit 1; }

# Latest GitHub Actions run per check name on a commit: <name>\t<status>\t<conclusion>\t<started_at>
runs_of() {  # $1 = commit sha
  gh_retry api --paginate "repos/$repo/commits/$1/check-runs?per_page=100" \
    -q '.check_runs[] | select(.app.slug == "github-actions") | [.name, .status, (.conclusion // ""), .started_at] | @tsv' \
    | sort -t$'\t' -k1,1 -k4,4r | awk -F'\t' '!seen[$1]++'
}
fetch_runs() { runs_of "$src_sha"; }

# <status>\t<conclusion> of one gate in a runs table ($1 runs, $2 gate); empty when the gate has no run.
gate_row() { printf '%s\n' "$1" | awk -F'\t' -v g="$2" '$1 == g { print $2 "\t" $3 }'; }

# Classify every gate from $runs into newline-separated lists:
#   pending_names — gates with no run yet or not completed (just the names; the progress-change key)
#   pending       — the same, with detail ("browser-e2e: still in_progress", "kind-deploy: no run on abc1234")
#   failed        — completed gates whose conclusion isn't success (skipped ones are resolved below)
#   inherited     — skipped gates accepted from the last commit they ran on (for the summary line)
classify() {
  pending_names=""; pending=""; failed=""; inherited=""
  local gate row status conclusion skipped=""
  for gate in $REQUIRED; do
    row="$(gate_row "$runs" "$gate")"
    status="$(cut -f1 <<<"$row")"; conclusion="$(cut -f2 <<<"$row")"
    if [[ -z "$row" ]]; then
      pending_names+="$gate "; pending+="$gate: no run on ${src_sha:0:7}"$'\n'
    elif [[ "$status" != "completed" ]]; then
      pending_names+="$gate "; pending+="$gate: still $status"$'\n'
    elif [[ "$conclusion" == "skipped" ]]; then
      skipped+="$gate "
    elif [[ "$conclusion" != "success" ]]; then
      failed+="$gate: $conclusion"$'\n'
    fi
  done
  # Skipped gates only count once nothing on the tip itself is pending (the walk costs one API call per commit).
  if [[ -z "$pending_names" && -n "$skipped" ]]; then resolve_skipped "$skipped"; fi
}

# A gate skipped on the tip inherits the result of the last commit it RAN on — reached through an unbroken
# first-parent chain of commits where it was skipped by the path filter (changes = success). See the header.
resolve_skipped() {  # $1 = space-separated gate names skipped on $src_sha
  local gate sha n verdict cache rows row status conclusion crow
  local shas; shas="$(git rev-list --first-parent -n "$(( GATE_WALK_MAX + 1 ))" "$src_sha" | sed 1d)"
  cache="$(mktemp -d)"
  for gate in $1; do
    verdict=""; n=0
    for sha in $shas; do
      n=$(( n + 1 ))
      if [[ ! -f "$cache/$sha" ]]; then
        if ! runs_of "$sha" >"$cache/$sha"; then rm -f "$cache/$sha"; verdict="fail:check runs of ${sha:0:7} unreadable (gh failed)"; break; fi
      fi
      rows="$(cat "$cache/$sha")"
      row="$(gate_row "$rows" "$gate")"
      status="$(cut -f1 <<<"$row")"; conclusion="$(cut -f2 <<<"$row")"
      if [[ -z "$row" ]]; then
        verdict="fail:skipped on ${src_sha:0:7}, and ${sha:0:7} ($n back) has no $gate run — no green run to inherit"; break
      elif [[ "$status" != "completed" ]]; then
        verdict="pend:skipped on ${src_sha:0:7}; last code commit ${sha:0:7} ($n back) still $status"; break
      elif [[ "$conclusion" == "success" ]]; then
        verdict="ok:${sha:0:7} ($n back)"; break
      elif [[ "$conclusion" == "skipped" ]]; then
        crow="$(gate_row "$rows" changes)"
        if [[ "$(cut -f2 <<<"$crow")" != "success" ]]; then
          verdict="fail:skipped on ${src_sha:0:7}; ${sha:0:7} ($n back) also skipped it but its changes gate is '$(cut -f2 <<<"$crow")' — the skip isn't the path filter's"; break
        fi
      else
        verdict="fail:skipped on ${src_sha:0:7}; last code commit ${sha:0:7} ($n back) is $conclusion"; break
      fi
    done
    [[ -n "$verdict" ]] || verdict="fail:skipped on ${src_sha:0:7} and on the $n first-parent commits before it (GATE_WALK_MAX=$GATE_WALK_MAX) — no ran-and-green commit to inherit"
    case "$verdict" in
      ok:*)   inherited+="$gate ← ${verdict#ok:}"$'\n' ;;
      pend:*) pending_names+="$gate "; pending+="$gate: ${verdict#pend:}"$'\n' ;;
      fail:*) failed+="$gate: ${verdict#fail:}"$'\n' ;;
    esac
  done
  rm -rf "$cache"
}

refuse_gates() {  # $1 = heading, $2 = newline-separated reasons
  echo "promote: REFUSED — ${source}@${src_sha:0:7} $1" >&2
  printf '%s' "$2" | sed '/^$/d; s/^/  - /' >&2
  exit 1
}

if (( ! wait )); then
  runs="$(fetch_runs)"
  classify
  if [[ -n "$pending$failed" ]]; then refuse_gates "is not green for $target:" "$pending$failed"; fi
else
  deadline=$(( WAIT_TIMEOUT_MIN * 60 )); SECONDS=0; last_key="<none>"
  echo "promote: --wait — polling ${source}@${src_sha:0:7}'s gates every ${WAIT_INTERVAL}s (timeout ${WAIT_TIMEOUT_MIN}m)."
  while :; do
    if runs="$(fetch_runs)"; then
      classify
      if [[ -z "$pending_names" ]]; then break; fi
      if [[ "$pending_names" != "$last_key" ]]; then
        last_key="$pending_names"
        detail="$(printf '%s' "$pending" | sed '/^$/d' | sed 's/: no run on [0-9a-f]*/ (no run yet)/; s/: still \(.*\)/ (\1)/' | paste -sd, - | sed 's/,/, /g')"
        msg="promote: [$(( SECONDS / 60 ))m$(( SECONDS % 60 ))s] waiting on $(wc -w <<<"$pending_names" | tr -d ' ') gate(s): $detail"
        if [[ -n "$failed" ]]; then msg+="  — already red: $(printf '%s' "$failed" | sed '/^$/d' | paste -sd, - | sed 's/,/, /g')"; fi
        echo "$msg"
      fi
    else
      echo "promote: [$(( SECONDS / 60 ))m$(( SECONDS % 60 ))s] couldn't read check runs (gh failed) — retrying." >&2
      if [[ -z "${pending+x}" ]]; then pending_names="$REQUIRED"; pending="(check runs unreadable)"$'\n'; failed=""; fi
    fi
    if (( SECONDS >= deadline )); then
      refuse_gates "— timed out after ${WAIT_TIMEOUT_MIN}m waiting for $target's gates; still pending:" "$pending$failed"
    fi
    left=$(( deadline - SECONDS )); nap=$WAIT_INTERVAL
    if (( left < nap )); then nap=$left; fi
    sleep "$nap"
  done
  echo "promote: all gates completed after $(( SECONDS / 60 ))m$(( SECONDS % 60 ))s."
  if [[ -n "$failed" ]]; then refuse_gates "is not green for $target:" "$failed"; fi

  # The wait took time: re-read both stages. Never promote a commit other than the one checked.
  fetch_stages
  now_src="$(git rev-parse "origin/$source")"
  if [[ "$now_src" != "$src_sha" ]]; then
    echo "promote: REFUSED — origin/$source moved during the wait (${src_sha:0:7} → ${now_src:0:7})." >&2
    echo "         The gates checked belong to ${src_sha:0:7}; re-run promote.sh to check the new tip." >&2
    exit 1
  fi
  dst_sha="$(git rev-parse "origin/$target")"
  check_ff
fi

echo "promote: $source → $target  ${dst_sha:0:7}..${src_sha:0:7}  (all gates green: ${REQUIRED// /, })"
if [[ -n "$inherited" ]]; then
  echo "promote: skipped on ${src_sha:0:7} (no code change since) — green on the last commit they ran on:"
  printf '%s' "$inherited" | sed '/^$/d; s/^/  - /'
fi
git log -n 40 --format='  %h %s' "$dst_sha..$src_sha"   # -n, not | head: under pipefail a SIGPIPE'd git log would abort
[[ "${DRY_RUN:-}" == "1" ]] && { echo "promote: DRY_RUN — not pushing (would push ${src_sha:0:7} to refs/heads/$target)."; exit 0; }

# Bounded push. On a failure (timeout, dropped connection, transient reject) re-read the stage before retrying:
# a push can land and still report failure, and the stage may have moved meanwhile — never push blind.
push_stage() {
  local n=1 rc now
  while :; do
    rc=0; run_bounded "$NET_TIMEOUT" git push origin "$src_sha:refs/heads/$target" || rc=$?
    if (( rc == 0 )); then return 0; fi
    echo "promote: git push failed (exit $rc$( (( rc == 124 )) && echo ', timed out')) — re-checking origin/$target." >&2
    if run_bounded "$NET_TIMEOUT" git fetch -q origin "$target"; then
      now="$(git rev-parse "origin/$target")"
      if [[ "$now" == "$src_sha" ]]; then echo "promote: origin/$target is already ${src_sha:0:7} — the push landed."; return 0; fi
      if [[ "$now" != "$dst_sha" ]]; then
        echo "promote: REFUSED — origin/$target moved to ${now:0:7} during the push (expected ${dst_sha:0:7}). Investigate; never force-push a stage." >&2
        exit 1
      fi
    fi
    if (( n >= NET_TRIES )); then
      echo "promote: REFUSED — push of ${src_sha:0:7} to $target failed $n time(s); origin/$target unchanged as far as we can tell. Re-run." >&2
      exit 1
    fi
    echo "promote: retrying the push in $(( n * NET_BACKOFF ))s (attempt $(( n + 1 ))/$NET_TRIES)." >&2
    sleep $(( n * NET_BACKOFF )); n=$(( n + 1 ))
  done
}
push_stage
echo "promote: $target is now ${src_sha:0:7}."
