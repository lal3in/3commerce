#!/usr/bin/env bash
# Bring up the FULL local env the light way (ADR-0009 bare-run): only the infra set (lib/infra.sh — Postgres,
# RabbitMQ, Valkey, Kafka, the portals and the LGTM observability stack) in Docker, every app process on the
# host — so it never triggers the 13-image build that OOMs a small Docker VM.
# The infra is all-or-nothing: step 1 brings EVERY member up (healing a partial state — missing/stopped members
# start, unhealthy ones restart) and waits on every healthcheck + probe, or exits 1 naming what is not ready.
# Usage: scripts/dev-up.sh [--fresh] [--with-frontends] [--seed] [--dummy-data|--data empty|catalog|smoke|dummy|full|exhaustive|mirror-prod]
#   --fresh  Wipe the local DB volume first (dev-down --clean), so you always get a truly clean start:
#            empty Postgres -> latest migrations -> fresh seed, on latest-built code. Use it whenever
#            state has drifted (e.g. a demo run mutated data) or you just want a guaranteed-clean env.
# Exit: 0 = "Up."; 3 = up but something NOT READY; otherwise the seed's failure — 5 = the catalog import (--seed)
#       never landed, 1/4 = the demo seed (dev-dummy-data.sh) failed a required step / had unexpected failures.
# Maintain: services + migrations derive from lib/services.sh, the infra set from lib/infra.sh (auto) — nothing to edit here.
set -euo pipefail
cd "$(dirname "$0")/.."
source scripts/lib/preflight.sh
source scripts/lib/services.sh
source scripts/lib/procs.sh
export INFRA_SET=full   # the dev stack is always the FULL infra set (lib/infra.sh); `core` is a CI-only trim
source scripts/lib/volumes.sh   # also sources lib/infra.sh
source scripts/lib/release.sh   # release_revision: what the build stamps (ADR-0064)
source scripts/lib/glitchtip.sh # SENTRY_DSN of the dev error inbox (ADR-0067)
source scripts/lib/client-ip.sh # the storefront's client-IP signing key (ADR-0081)
export DOTNET_ROOT="${DOTNET_ROOT:-$HOME/.dotnet}"
export PATH="$DOTNET_ROOT:$PATH:$DOTNET_ROOT/tools"

WITH_FRONTENDS=0; SEED=0; DATA_PROFILE="empty"; FRESH=0; SEED_RC=0
while [[ $# -gt 0 ]]; do
  case "$1" in
    --fresh) FRESH=1; shift ;;
    --with-frontends) WITH_FRONTENDS=1; shift ;;
    --seed) SEED=1; DATA_PROFILE="catalog"; shift ;;
    --dummy-data) DATA_PROFILE="dummy"; shift ;;
    --data) DATA_PROFILE="$2"; shift 2 ;;
    *) echo "Unknown argument: $1" >&2; exit 2 ;;
  esac
done

require_docker
if (( WITH_FRONTENDS )); then require_storefront_deps src/Storefront; fi   # pnpm + locked deps (ADR-0070)

if (( FRESH )); then
  # Truly clean start: stop anything running and DROP the Postgres data volume so the DB is recreated
  # empty (init-databases.sql reruns) — otherwise stale/mutated data survives across restarts because
  # `docker compose down` (without -v) keeps the named volume.
  echo "== 0/4 fresh: wiping local stack + DB volume =="
  # Only the orphaned-volume lines are worth showing from a good teardown (see lib/volumes.sh) — but a teardown
  # that could not prove the infra fully down must stop us: a "fresh" start on top of survivors is not fresh.
  down_log="$(scripts/dev-down.sh --clean 2>&1)" || { echo "$down_log" >&2; echo "dev-down --clean failed — not starting on top of it." >&2; exit 1; }
  grep -E '^  removed orphaned volume' <<<"$down_log" || true
fi

echo "== 1/4 infra (all-or-nothing: Postgres + RabbitMQ + Valkey + Kafka + Kafka-UI + pgAdmin + GlitchTip + LGTM observability + Pyroscope) =="
infra_up || { echo "Infra is NOT fully up (see above) — fix it, or clear it with scripts/dev-down.sh, then re-run." >&2; exit 1; }
(( FRESH )) || report_app_stack_orphans
echo "  pgAdmin (all 14 DBs): http://localhost:5480  (admin@3commerce.dev / pgadmin_dev)"
echo "  Kafka UI:             http://localhost:8090  ·  RabbitMQ UI: http://localhost:15672 (guest/guest)"
echo "  Grafana (LGTM):       http://localhost:3001  (admin/admin)  ·  OTLP in: localhost:4317"
echo "  Pyroscope (profiles):  http://localhost:4040  (Grafana: Explore → Pyroscope; .NET profiles from Linux containers only — ADR-0068)"
echo "  GlitchTip (errors):    http://localhost:8000  ($(glitchtip_env GLITCHTIP_DEV_ADMIN_EMAIL) / $(glitchtip_env GLITCHTIP_DEV_ADMIN_PASSWORD))"
echo "  Loki: http://localhost:3100 · Tempo: http://localhost:3200 · Mimir: http://localhost:9009"

echo "== 2/4 build + migrate =="
# Stamp the build with this commit (+ "-dirty" for uncommitted tracked changes): every service then reports it as
# vcs.ref.head.revision / service.version on its telemetry and in its "Release identity:" startup log (ADR-0064).
GIT_SHA="$(release_revision)" dotnet build 3commerce.sln >/dev/null
echo "  release: $(release_version)+$(release_revision)"
for s in $(ef_projects); do
  dotnet ef database update -p "src/Services/$s/Infrastructure" -s "src/Services/$s/Api" --no-build >/dev/null 2>&1 \
    && echo "  migrated $s" || echo "  WARN migrate $s failed (see logs)"
done

echo "== 3/4 services (bare-run) =="
scripts/run-all.sh start

if (( WITH_FRONTENDS )); then
  echo "== frontends =="
  mkdir -p .run
  # These were fire-and-forget subshells with no .pid file, so `run-all.sh stop` could never reach
  # them: every restart left the previous generation alive and holding the port, invisible to all
  # the bookkeeping. Clear the port first, then record the pid like every other stack process.
  reap_port 3000 storefront
  # Start from a clean dev build dir: the process just reaped may have died mid-compile, and a half-written
  # .next leaves webpack-runtime pointing at chunks that were never emitted (every page 500s with
  # MODULE_NOT_FOUND until it is cleared). Costs one cold compile; the regression build uses .next-verify.
  rm -rf src/Storefront/.next
  reap_port 5200 admin
  reap_port 5300 supplier-portal
  # Frontend logs live in .run/ beside every service log. They used to go to /tmp, which macOS empties of
  # files untouched for ~3 days — a stack left running that long silently lost its frontend logs (the
  # process kept writing to an unlinked file nobody could read). Absolute path: the storefront line runs
  # after `cd`. The pid redirection is set up by the parent shell, so `.run/...` still resolves there.
  local_run="$(pwd)/.run"
  # Storefront telemetry (audit P1-2/P1-3): SSR spans go to the collector's OTLP/HTTP port (:4318 — @vercel/otel
  # speaks http/protobuf, not the gRPC :4317 the .NET services use); the /rum relay forwards browser RUM to the
  # collector's faro receiver (:8027). Errors (browser via /rum + SSR) also go to the GlitchTip inbox (ADR-0067;
  # STOREFRONT_SENTRY_DSN overrides). `-` keeps an explicitly-empty value (opt out) as is.
  ( cd src/Storefront && GATEWAY_URL=http://localhost:8080 \
      OTEL_EXPORTER_OTLP_ENDPOINT="${STOREFRONT_OTLP_ENDPOINT-http://localhost:4318}" \
      FARO_RECEIVER_URL="${FARO_RECEIVER_URL-http://localhost:8027/}" \
      SENTRY_DSN="${STOREFRONT_SENTRY_DSN-$(glitchtip_dsn storefront)}" \
      CLIENT_IP_SIGNING_KEY="$(client_ip_signing_key)" \
      nohup pnpm dev >"$local_run/storefront.log" 2>&1 & echo $! ) >.run/storefront.pid
  nohup env OTEL_EXPORTER_OTLP_ENDPOINT="${OTEL_EXPORTER_OTLP_ENDPOINT-http://localhost:4317}" SENTRY_DSN="${SENTRY_DSN-$(glitchtip_dsn backend)}" ASPNETCORE_URLS="http://localhost:5200" ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/Admin --no-build >"$local_run/admin.log" 2>&1 &
  echo $! >.run/admin.pid
  nohup env OTEL_EXPORTER_OTLP_ENDPOINT="${OTEL_EXPORTER_OTLP_ENDPOINT-http://localhost:4317}" SENTRY_DSN="${SENTRY_DSN-$(glitchtip_dsn backend)}" ASPNETCORE_URLS="http://localhost:5300" ASPNETCORE_ENVIRONMENT=Development dotnet run --project src/SupplierPortal --no-build >"$local_run/supplier-portal.log" 2>&1 &
  echo $! >.run/supplier-portal.pid
  disown -a 2>/dev/null || true
  echo "  storefront :3000 + admin :5200 + supplier portal :5300 starting"
fi

echo "== 4/4 health =="
# A service listens only once its MassTransit bus is up (AddServiceBus waits for its queues, bounded by
# Messaging:StartTimeoutSeconds = 120 s, then the process exits) — so poll every /health/ready until all answer
# 200, bounded, instead of a fixed sleep. Not listening yet = 000. Any still not 200 is reported NOT READY below.
NOT_READY=()
svc_code() { curl -s -o /dev/null -w '%{http_code}' -m 4 "http://localhost:$1/health/ready" 2>/dev/null || true; }
HEALTHED=( "${SERVICES[@]}" )
for entry in "${EDGE[@]}"; do [[ "${entry%%:*}" == gateway ]] || HEALTHED+=( "$entry" ); done
svc_start=$SECONDS
until (( SECONDS - svc_start >= ${DEV_UP_SERVICE_WAIT:-150} )); do
  all=1
  for entry in "${HEALTHED[@]}"; do [[ "$(svc_code "${entry##*:}")" == 200 ]] || { all=0; break; }; done
  (( all )) && break
  sleep 2
done
echo "  (waited $((SECONDS - svc_start))s for every service's /health/ready)"
for entry in "${HEALTHED[@]}"; do
  name="${entry%%:*}"; code="$(svc_code "${entry##*:}")"
  printf '  %-13s %s\n' "$name" "$code"
  [[ "$code" == 200 ]] || NOT_READY+=( "$name" )
done
echo "  gateway       $(curl -s -o /dev/null -w '%{http_code}' -m 4 http://localhost:8080/health 2>/dev/null)"

case "$DATA_PROFILE" in
  empty)
    ;;
  catalog)
    j=$(mktemp)
    curl -s -c "$j" -X POST http://localhost:8080/api/identity/login -H 'content-type: application/json' -d '{"email":"admin@3commerce.local","password":"dev-admin-password-1"}' -o /dev/null
    # The import runs inside the request. The gateway gives this one route 5 minutes (its own `catalog-import`
    # cluster; every other request gets 30 s) and a re-import that changes nothing writes and publishes nothing, so
    # it lands in seconds even on a 10k-product DB. A cold service can still refuse it: retry with a back-off, and
    # if it never lands say so and FAIL (exit non-zero below) — it used to continue silently to "Up." with an empty
    # or stale catalog (audit C6).
    for attempt in 1 2 3; do
      code="$(curl -s -m 330 -b "$j" -X POST http://localhost:8080/api/catalog/admin/import-runs -o /dev/null -w '%{http_code}')"
      echo "seed import: $code (attempt $attempt)"
      [[ "$code" == 2* ]] && break
      (( attempt < 3 )) && sleep $((attempt * 10))
    done
    if [[ "$code" != 2* ]]; then
      echo "!! catalog import FAILED after 3 attempts (last HTTP $code) — see .run/catalog.log" >&2
      SEED_RC=5
    fi
    # ADR-0079: Ordering sells only products whose status + publications it has heard of. Re-publish those facts for
    # data that predates them (idempotent; a no-op change for a fresh DB) so an upgraded dev DB keeps selling.
    echo "republish product facts: $(curl -s -b "$j" -X POST http://localhost:8080/api/catalog/admin/products/republish-facts -o /dev/null -w '%{http_code}')"
    rm -f "$j"
    ;;
  # The demo seed exits non-zero when a required step (e.g. a checkout) failed: finish bringing the stack up
  # anyway (the rest of the data is there), then say so and exit with its code — see SEED_RC below.
  smoke)
    scripts/dev-dummy-data.sh --profile smoke || SEED_RC=$?
    ;;
  dummy|full)
    scripts/dev-dummy-data.sh --profile full || SEED_RC=$?
    ;;
  exhaustive)
    scripts/dev-dummy-data.sh --profile exhaustive || SEED_RC=$?
    ;;
  mirror-prod)
    scripts/dev-dummy-data.sh --profile mirror-prod
    ;;
  *)
    echo "Unknown data profile '$DATA_PROFILE' (empty|catalog|smoke|dummy|full|exhaustive|mirror-prod)" >&2
    exit 2
    ;;
esac
# Readiness gate. "Up." must mean usable, not merely "processes started": several portals keep warming up
# long after their containers start (Mimir holds /ready back for its ring min-ready window; Kafka UI reports
# the cluster offline until its first poll), and a browser suite started on the word "Up" failed on exactly
# those. Wait for each (bounded), then say plainly what is and is not ready.
echo "== readiness =="
ready() { # label timeout_s command...
  local label="$1" limit="$2"; shift 2
  local start=$SECONDS
  until "$@" >/dev/null 2>&1; do
    if (( SECONDS - start >= limit )); then printf '  %-12s NOT READY after %ss\n' "$label" "$limit"; NOT_READY+=("$label"); return; fi
    sleep 2
  done
  printf '  %-12s ready (%ss)\n' "$label" "$((SECONDS - start))"
}
ready gateway    60 curl -fsS -m 4 http://localhost:8080/health
ready rabbitmq   60 curl -fsS -m 4 -u guest:guest http://localhost:15672/api/overview
ready pgadmin    90 curl -fsS -m 4 http://localhost:5480/misc/ping
ready kafka-ui  120 sh -c 'curl -fsS -m 4 http://localhost:8090/api/clusters | grep -q "\"status\":\"online\""'
ready grafana    90 curl -fsS -m 4 http://localhost:3001/api/health
ready loki      120 curl -fsS -m 4 http://localhost:3100/ready
ready tempo     120 curl -fsS -m 4 http://localhost:3200/ready
ready mimir     120 curl -fsS -m 4 http://localhost:9009/ready
ready pyroscope  60 curl -fsS -m 4 http://localhost:4040/ready
# The error inbox: healthy AND bootstrapped (the dev read-only token answers, so the projects + DSN keys exist).
ready glitchtip  90 bash -c 'source scripts/lib/glitchtip.sh && glitchtip_api projects/ | grep -q "\"slug\": \"backend\""'
if (( WITH_FRONTENDS )); then
  ready storefront 180 curl -fsS -m 20 -o /dev/null http://localhost:3000/
  ready admin       90 curl -fsS -m 10 -o /dev/null http://localhost:5200/
  ready supplier    90 curl -fsS -m 10 -o /dev/null http://localhost:5300/
fi
if (( ${#NOT_READY[@]} )); then
  echo "Up, but NOT READY: ${NOT_READY[*]} — see scripts/doctor.sh. Exiting 3 so a chained test run does not start on a half-ready stack."
  exit 3
fi
if (( SEED_RC != 0 )); then
  echo "Up, but the seed FAILED (exit $SEED_RC): see the !! lines above (and .run/dev-dummy-data/summary.jsonl for the demo seed). Stop with: scripts/dev-down.sh"
  exit "$SEED_RC"
fi
echo "Up. Stop with: scripts/dev-down.sh"
