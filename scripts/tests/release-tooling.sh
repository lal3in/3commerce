#!/usr/bin/env bash
# release-tooling.sh — hermetic checks for the release scripts (audit C5, ADR-0058 amendment). e2e-verify A9b.
#
# No network, no GitHub: a throwaway bare repo is `origin`, a fake `gh` on PATH answers from check-run JSON
# written per commit (the GitHub API shape, so promote.sh's real jq filter runs), and a fake ssh transport
# can stall a fetch or a push. Proves:
#   gate semantics   — a docs-only tip inherits its skipped heavy gates only from the last commit they RAN on,
#                      through commits whose `changes` gate passed; red/neutral/unknown-app/unbounded → refused
#   hang guard       — a stalled fetch or push is killed (NET_TIMEOUT) and retried, not hung for 20 minutes;
#                      a push that landed but stalled is detected by re-fetching the stage
#   gh resilience    — a 502 on a read is retried; a merge reported failed but actually done counts as merged
#   prod key set     — launch.sh --env prod mints its keys once (mode 600), reuses them on --reuse, re-mints on
#                      --fresh, refuses a damaged file; rotate-secrets.sh --launch-env rotates keeping the old MFA
#                      key as previous, --drop-previous-mfa finishes it
#
# Needs: git, jq, perl. ~30 s. Exit 0 all passed · 1 a check failed.
set -uo pipefail

ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
for t in git jq perl; do command -v "$t" >/dev/null || { echo "release-tooling: SKIP — $t not installed"; exit 0; }; done

T="$(mktemp -d "${TMPDIR:-/tmp}/3c-release-tooling.XXXXXX")"
trap 'rm -rf "$T"' EXIT
fails=0; passes=0
ok()  { passes=$(( passes + 1 )); echo "  ok   $*"; }
bad() { fails=$(( fails + 1 )); echo "  FAIL $*"; }

# ── fixtures: origin + clone. test=c1; develop = c1 ← c2 (code) ← c3 (docs) ← c4 (docs) ───────────────────
export GIT_CONFIG_GLOBAL="$T/gitconfig" GIT_CONFIG_NOSYSTEM=1
git config --file "$GIT_CONFIG_GLOBAL" user.email t@example.invalid
git config --file "$GIT_CONFIG_GLOBAL" user.name test
git config --file "$GIT_CONFIG_GLOBAL" init.defaultBranch develop
git config --file "$GIT_CONFIG_GLOBAL" core.hooksPath /dev/null
git init -q --bare "$T/origin.git"
git clone -q "$T/origin.git" "$T/work" 2>/dev/null
cd "$T/work" || exit 1
commit() { mkdir -p "$(dirname "$1")"; echo "$RANDOM" >>"$1"; git add "$1"; git commit -qm "$2"; git rev-parse HEAD; }
C1="$(commit src/a.cs c1)"; git push -q origin HEAD:refs/heads/develop HEAD:refs/heads/test
C2="$(commit src/b.cs c2)"; C3="$(commit docs/x.md c3)"; C4="$(commit docs/y.md c4)"
git push -q origin HEAD:refs/heads/develop

# ── fake gh ──────────────────────────────────────────────────────────────────────────────────────────────
mkdir -p "$T/bin" "$T/runs" "$T/gh"
cat >"$T/bin/gh" <<'GH'
#!/usr/bin/env bash
# Answers promote.sh / pr-merge-on-green.sh from files under $FAKE_GH. FAKE_GH_FAIL=N: the first N calls fail with a 502.
s="$FAKE_GH"; n=$(( $(cat "$s/calls" 2>/dev/null || echo 0) + 1 )); echo "$n" >"$s/calls"
if (( n <= ${FAKE_GH_FAIL:-0} )); then echo '{"message":"Server Error"}'; echo "HTTP 502: Bad Gateway" >&2; exit 1; fi
q=""; for ((i = 1; i <= $#; i++)); do [[ "${!i}" == "-q" ]] && { j=$(( i + 1 )); q="${!j}"; }; done
case "$1 $2" in
  "auth status") exit 1 ;;
  "repo view") echo "o/r" ;;
  "api --paginate")
    sha="$(sed -nE 's#.*/commits/([0-9a-f]+)/check-runs.*#\1#p' <<<"$3")"
    f="$FAKE_RUNS/$sha.json"; [[ -f "$f" ]] || f="$s/no-runs.json"
    jq -r "$q" "$f" ;;
  "api -X") exit 0 ;;
  "pr view")
    jq -n -r --arg state "$(cat "$s/state")" '{state: $state, mergeable: "MERGEABLE", baseRefName: "develop", headRefName: "chore/x"}' \
      | jq -r "$q" ;;
  "pr checks") cat "$s/checks" ;;
  "pr merge") echo MERGED >"$s/state"; echo "HTTP 502: Bad Gateway (merge request)" >&2; exit 1 ;;
  *) echo "fake gh: unhandled: $*" >&2; exit 1 ;;
esac
GH
chmod +x "$T/bin/gh"
export PATH="$T/bin:$PATH" FAKE_GH="$T/gh" FAKE_RUNS="$T/runs"
echo '{"total_count":0,"check_runs":[]}' >"$FAKE_GH/no-runs.json"
export NET_TIMEOUT=3 GH_TIMEOUT=5 NET_TRIES=2 NET_BACKOFF=1

# runs <sha> "<gate>:<conclusion|in_progress>[@app] …" — check-run JSON for one commit (GitHub API shape).
runs() {
  local sha="$1" spec item name rest concl app
  for item in $2; do
    name="${item%%:*}"; rest="${item#*:}"; app="github-actions"
    [[ "$rest" == *@* ]] && { app="${rest#*@}"; rest="${rest%@*}"; }
    concl="$rest"
    if [[ "$concl" == in_progress ]]; then
      jq -n --arg n "$name" --arg a "$app" '{name:$n,status:"in_progress",conclusion:null,started_at:"2026-12-01T10:00:00Z",app:{slug:$a}}'
    else
      jq -n --arg n "$name" --arg c "$concl" --arg a "$app" --arg t "2026-12-01T10:0$([[ $app == github-actions ]] && echo 0 || echo 5):00Z" \
        '{name:$n,status:"completed",conclusion:$c,started_at:$t,app:{slug:$a}}'
    fi
  done | jq -s '{total_count: length, check_runs: .}' >"$FAKE_RUNS/$sha.json"
}
LIGHT="changes:success build-test:success integration:success"
GREEN="$LIGHT browser-e2e:success compose-smoke:success kind-deploy:success"
SKIP="$LIGHT browser-e2e:skipped compose-smoke:skipped kind-deploy:skipped"

promote() {  # $1 = expected exit; rest = env assignments. Output in $out.
  local want="$1"; shift
  rm -f "$FAKE_GH/calls"; SECONDS=0
  out="$(env "$@" DRY_RUN="${DRY_RUN-1}" "$ROOT/scripts/promote.sh" test ${WAIT:+--wait} 2>&1)"; rc=$?
  took=$SECONDS
  [[ "$rc" == "$want" ]] || { echo "$out" | sed 's/^/        | /'; return 1; }
}
has() { grep -qF -- "$1" <<<"$out"; }

echo "release-tooling: promote.sh gate semantics"
rm -f "$FAKE_RUNS"/*; runs "$C4" "$GREEN"
promote 0 && has "DRY_RUN — not pushing" && ok "all six gates success on the tip → promotable" || bad "green tip"

runs "$C4" "$SKIP"; runs "$C3" "$SKIP"; runs "$C2" "$GREEN"
promote 0 && has "browser-e2e ← ${C2:0:7} (2 back)" && has "kind-deploy ← ${C2:0:7}" \
  && ok "docs-only tip inherits skipped heavy gates from the last code commit (2 back)" || bad "inherit from last code commit"

runs "$C2" "$LIGHT browser-e2e:failure compose-smoke:success kind-deploy:success"
promote 1 && has "browser-e2e: skipped on ${C4:0:7}; last code commit ${C2:0:7} (2 back) is failure" \
  && ok "docs-only tip whose last code commit is red → refused" || bad "red last code commit"

runs "$C2" "$GREEN"; runs "$C3" "changes:failure build-test:success integration:success browser-e2e:skipped compose-smoke:skipped kind-deploy:skipped"
promote 1 && has "its changes gate is 'failure'" && ok "a skip caused by a failed changes job is not inherited" || bad "failed changes on the way"

runs "$C3" "$SKIP"
promote 1 GATE_WALK_MAX=1 && has "GATE_WALK_MAX=1" && ok "no ran-and-green commit within GATE_WALK_MAX → refused" || bad "walk bound"

runs "$C2" "$LIGHT browser-e2e:in_progress compose-smoke:success kind-deploy:success"
promote 1 && has "last code commit ${C2:0:7} (2 back) still in_progress" && ok "last code commit still running → pending, refused without --wait" || bad "ancestor in progress"
WAIT=1 promote 1 WAIT_TIMEOUT_MIN=0 && has "timed out after 0m" && has "still in_progress" \
  && ok "--wait keeps waiting on the last code commit's running gate (times out here)" || bad "--wait on ancestor"
runs "$C2" "$GREEN"
WAIT=1 promote 0 WAIT_INTERVAL=1 && has "browser-e2e ← ${C2:0:7}" && has "DRY_RUN" && ok "--wait path inherits and re-checks the stage" || bad "--wait inherit"

rm -f "$FAKE_RUNS/$C3.json"; runs "$C2" "$GREEN"
promote 1 && has "has no browser-e2e run" && ok "a commit on the way with no runs breaks the chain → refused" || bad "missing ancestor runs"

runs "$C4" "$LIGHT browser-e2e:neutral compose-smoke:success kind-deploy:success"
promote 1 && has "browser-e2e: neutral" && ok "neutral is not green" || bad "neutral"

runs "$C4" "$LIGHT browser-e2e:failure browser-e2e:success@evil-app compose-smoke:success kind-deploy:success"
promote 1 && has "browser-e2e: failure" && ok "a same-named check run from another app is ignored" || bad "app spoof"

echo "release-tooling: network guards"
runs "$C4" "$GREEN"
promote 0 FAKE_GH_FAIL=1 && has "attempt 1/2 failed" && ok "a gh 502 is retried" || bad "gh retry"

# Fake ssh transport (simple variant): runs the remote command locally, or stalls per FAKE_SSH_MODE.
cat >"$T/bin/fake-ssh" <<'SSH'
#!/bin/sh
for a; do cmd="$a"; done
case "$FAKE_SSH_MODE:$cmd" in
  hang-all:*) exec sleep 600 ;;
  hang-push:git-receive-pack*) exec sleep 600 ;;
  landed-push:git-receive-pack*) sh -c "$cmd"; exec sleep 600 ;;
  *) exec sh -c "$cmd" ;;
esac
SSH
chmod +x "$T/bin/fake-ssh"
git remote set-url origin "ssh://fake$T/origin.git"
SSHENV=(GIT_SSH_COMMAND="$T/bin/fake-ssh" GIT_SSH_VARIANT=simple)

promote 1 "${SSHENV[@]}" FAKE_SSH_MODE=hang-all && has "couldn't fetch" && (( took < 20 )) \
  && ok "stalled fetch: killed + retried, refused in ${took}s (NET_TIMEOUT=3 ×2)" || bad "fetch hang guard (rc=$rc, ${took}s)"

DRY_RUN=0 promote 1 "${SSHENV[@]}" FAKE_SSH_MODE=hang-push && has "failed 2 time(s)" && (( took < 30 )) \
  && [[ "$(git --git-dir="$T/origin.git" rev-parse test)" == "$C1" ]] \
  && ok "stalled push: killed, stage re-checked, retried, refused in ${took}s; test unchanged" || bad "push hang guard (rc=$rc, ${took}s)"

DRY_RUN=0 promote 0 "${SSHENV[@]}" FAKE_SSH_MODE=landed-push && has "the push landed" && (( took < 20 )) \
  && [[ "$(git --git-dir="$T/origin.git" rev-parse test)" == "$C4" ]] \
  && ok "push that landed but stalled: detected by re-fetching the stage (${took}s), no second push" || bad "landed push (rc=$rc, ${took}s)"
git remote set-url origin "$T/origin.git"

echo "release-tooling: pr-merge-on-green.sh"
echo OPEN >"$FAKE_GH/state"
printf 'pass\t%s\thttps://github.com/o/r/actions/runs/1/job/1\n' changes build-test integration browser-e2e >"$FAKE_GH/checks"
rm -f "$FAKE_GH/calls"
out="$(FAKE_GH_FAIL=1 INTERVAL=1 MERGE_RECHECK_DELAY=0 "$ROOT/scripts/pr-merge-on-green.sh" 7 2>&1)"; rc=$?
[[ "$rc" == 0 ]] && has "the merge went through despite the error" \
  && ok "502 on a read retried; merge reported failed but MERGED → exit 0" || { echo "$out" | sed 's/^/        | /'; bad "pr-merge 502 (rc=$rc)"; }

echo "release-tooling: launch.sh --env prod key set (scripts/lib/prod-secrets.sh)"
export PROD_SECRETS_FILE="$T/secrets/.secrets.prod"
val() { sed -n "s/^$1=//p" "$PROD_SECRETS_FILE"; }
mode_of() { perl -e 'printf "%o", (stat shift)[2] & 0777' "$1"; }
ensure() { ( cd "$ROOT" && source scripts/lib/prod-secrets.sh && prod_secrets_ensure "$1" >/dev/null && printf '%s|%s' "$MFA_SECRET_KEY" "$INTERNAL_AUTH_PUBLIC_KEY" ); }
first="$(ensure reuse)"; mfa1="$(val MFA_SECRET_KEY)"
[[ -n "$first" && -n "$mfa1" && "$(mode_of "$PROD_SECRETS_FILE")" == 600 && "$first" == "$mfa1|"*"BEGIN PUBLIC KEY"* ]] \
  && ok "first prod launch mints the set and saves it mode 600" || bad "mint + save (mode $(mode_of "$PROD_SECRETS_FILE" 2>/dev/null))"
[[ "$(ensure reuse)" == "$first" ]] && ok "--reuse loads the SAME keys (MFA key + ES256 keypair survive a relaunch)" || bad "reuse keeps keys"
( cd "$ROOT" && scripts/rotate-secrets.sh --launch-env >/dev/null ) && mfa2="$(val MFA_SECRET_KEY)" \
  && [[ "$mfa2" != "$mfa1" && "$(val MFA_PREVIOUS_SECRET_KEYS)" == "$mfa1" && "$(ensure reuse)" != "$first" && "$(mode_of "$PROD_SECRETS_FILE")" == 600 ]] \
  && ok "rotate-secrets.sh --launch-env rotates every key, keeps the old MFA key as previous" || bad "launch-env rotation"
( cd "$ROOT" && scripts/rotate-secrets.sh --launch-env --drop-previous-mfa >/dev/null ) \
  && [[ -z "$(val MFA_PREVIOUS_SECRET_KEYS)" && "$(val MFA_SECRET_KEY)" == "$mfa2" ]] \
  && ok "--drop-previous-mfa finishes the rotation" || bad "drop previous MFA key"
ensure fresh >/dev/null && [[ "$(val MFA_SECRET_KEY)" != "$mfa2" ]] && ok "--fresh mints a new set (its data is dropped too)" || bad "fresh re-mints"
grep -v '^MFA_SECRET_KEY=' "$PROD_SECRETS_FILE" >"$T/damaged" && cp "$T/damaged" "$PROD_SECRETS_FILE"
if ensure reuse >/dev/null 2>&1; then bad "a damaged key file must refuse the launch"; else ok "a damaged key file refuses the launch (never silently re-minted)"; fi
grep -qx 'deploy/.secrets.\*' "$ROOT/.gitignore" && grep -qx 'deploy/.secrets.\*' "$ROOT/.dockerignore" \
  && ok "the key file is git-ignored and kept out of every Docker build context" || bad "ignore rules for deploy/.secrets.*"

echo "release-tooling: $passes passed, $fails failed"
(( fails == 0 ))
