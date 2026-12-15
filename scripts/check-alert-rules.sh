#!/usr/bin/env bash
# check-alert-rules.sh — prove the Grafana alert rules (ADR-0065, ADR-0089) are provisioned and evaluate on the RUNNING
# stack (bare-run dev with the full infra set; Grafana :3001, Mimir :9009, Loki :3100).
#
#   1. Grafana provisioned exactly the rules of rules.yml (same tc-* uids).
#   2. Grafana's own evaluation: no rule's health is "error" (its lastError is printed).
#   3. Every rule's query (refId A) is run directly against its datasource — it must parse and execute — and the
#      SOURCE rules, whose metric always exists on a healthy stack, must return at least one series. That is what keeps a
#      rule from being silently inert because its metric is missing or renamed (audit ops 13).
#
# Usage: scripts/check-alert-rules.sh [--wait SECONDS]
#   --wait  retry the source-series check for up to SECONDS (a fresh stack: the ledger trial balance runs every 5 min,
#           the first OTLP export after 60 s). Default 0.
# Exit: 0 all good · 1 a check failed · 2 Grafana/Mimir not reachable (skip, not a failure of the rules).
# Used by e2e-verify.sh L20e; the rule list is docs/runbooks/observability.md § Alerts.
set -uo pipefail
cd "$(dirname "$0")/.."

WAIT=0
[[ "${1:-}" == --wait ]] && WAIT="${2:-0}"
GRAFANA="http://localhost:3001"; AUTH="admin:${GRAFANA_ADMIN_PASSWORD:-admin}"
MIMIR="http://localhost:9009/prometheus/api/v1/query"; LOKI="http://localhost:3100/loki/api/v1/query"
RULES_FILE="deploy/observability/grafana/provisioning/alerting/rules.yml"

# Rules whose metric exists whenever the stack is healthy (each returns a series even when nothing is wrong).
SOURCE_RULES="tc-service-not-ready tc-postgres-down tc-postgres-connections tc-rabbitmq-down tc-rabbitmq-resource-alarm
tc-disk-almost-full tc-outbox-backlog tc-checkout-stuck-sagas tc-checkout-orphan-attempts tc-ledger-imbalance"

provisioned="$(curl -fsS -m 5 -u "$AUTH" "$GRAFANA/api/v1/provisioning/alert-rules" 2>/dev/null)" || {
  echo "check-alert-rules: Grafana not reachable at $GRAFANA — skipped"; exit 2; }
curl -fsS -m 5 -o /dev/null "${MIMIR%/api/v1/query}/api/v1/status/buildinfo" 2>/dev/null \
  || curl -fsS -m 5 -o /dev/null "http://localhost:9009/ready" 2>/dev/null || { echo "check-alert-rules: Mimir not reachable — skipped"; exit 2; }

state="$(curl -fsS -m 10 -u "$AUTH" "$GRAFANA/api/prometheus/grafana/api/v1/rules" 2>/dev/null)"

check_once() { # $1 = 1 → also print the passing lines
  WANT="$(grep -oE '^      - uid: tc-[a-z0-9-]+' "$RULES_FILE" | awk '{print $3}' | sort | tr '\n' ' ')" \
  SOURCE_RULES="$SOURCE_RULES" MIMIR="$MIMIR" LOKI="$LOKI" VERBOSE="$1" PROVISIONED="$provisioned" STATE="$state" python3 - <<'PY'
import json, os, sys, urllib.parse, urllib.request

want = os.environ["WANT"].split()
source = set(os.environ["SOURCE_RULES"].split())
verbose = os.environ["VERBOSE"] == "1"
rules = [r for r in json.loads(os.environ["PROVISIONED"]) if r.get("uid", "").startswith("tc-")]
fails = []

got = sorted(r["uid"] for r in rules)
if got != sorted(want):
    fails.append("provisioned %d rule(s), rules.yml has %d — missing %s, extra %s"
                 % (len(got), len(want), sorted(set(want) - set(got)), sorted(set(got) - set(want))))
elif verbose:
    print("  ok   %d rules provisioned (= rules.yml)" % len(got))

try:
    groups = json.loads(os.environ["STATE"] or "{}").get("data", {}).get("groups", [])
except ValueError:
    groups = []
health = {}
for g in groups:
    for r in g.get("rules", []):
        health[r.get("name")] = (r.get("health"), r.get("lastError", ""))
for r in rules:
    h, err = health.get(r["title"], (None, ""))
    if h == "error":
        fails.append("%s: Grafana evaluation error: %s" % (r["uid"], err[:200]))

def query(ds, expr):
    url = os.environ["LOKI" if ds == "loki" else "MIMIR"] + "?" + urllib.parse.urlencode({"query": expr})
    try:
        with urllib.request.urlopen(url, timeout=15) as resp:
            body = json.load(resp)
    except urllib.error.HTTPError as e:
        return None, "HTTP %d %s" % (e.code, e.read()[:200].decode("utf-8", "replace"))
    except Exception as e:  # noqa: BLE001 — report, never crash the check
        return None, str(e)[:200]
    if body.get("status") != "success":
        return None, body.get("error", "status " + str(body.get("status")))
    return len(body.get("data", {}).get("result", [])), ""

for r in sorted(rules, key=lambda r: r["uid"]):
    a = next((d for d in r.get("data", []) if d.get("refId") == "A"), None)
    if a is None:
        fails.append("%s: no query A" % r["uid"]); continue
    n, err = query(a.get("datasourceUid"), a["model"]["expr"])
    if n is None:
        fails.append("%s: query does not evaluate: %s" % (r["uid"], err))
    elif r["uid"] in source and n == 0:
        fails.append("%s: no series — the metric this rule watches is missing" % r["uid"])
    elif verbose:
        print("  ok   %-30s %d series%s" % (r["uid"], n, "  (source)" if r["uid"] in source else ""))

for f in fails:
    print("  FAIL " + f)
sys.exit(1 if fails else 0)
PY
}

t0=$SECONDS
until out="$(check_once 0)"; do
  if (( SECONDS - t0 >= WAIT )); then
    check_once 1; echo "check-alert-rules: FAILED"; exit 1
  fi
  sleep 15
  state="$(curl -fsS -m 10 -u "$AUTH" "$GRAFANA/api/prometheus/grafana/api/v1/rules" 2>/dev/null)"
done
check_once 1
echo "check-alert-rules: all $(grep -cE '^      - uid: tc-' "$RULES_FILE") rules provisioned, healthy in Grafana, and every query evaluates"
