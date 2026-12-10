#!/usr/bin/env bash
#
# launch.sh — bring the full containerized 3commerce stack up (ADR-0021).
#
#   scripts/launch.sh [--fresh|--reuse] [--env dev|prod]
#
#   --fresh   drop the Postgres volume first -> init SQL re-runs, migrations re-apply,
#             empty catalog: a brand-new deployment.
#   --reuse   keep existing data; just (re)launch (default).
#   --env dev committed dev ES256 keys, admin auto-seeded (default).
#   --env prod a freshly minted keypair is injected and the BL-11 secret gate is enforced.
#             Notifications refuses to boot on its logging-only email sender unless you opt in to a
#             sandbox: NOTIFICATIONS_ALLOW_LOGGING_SENDER=true scripts/launch.sh --env prod
#
# The catalog is NOT auto-seeded: after a fresh launch, log into the admin Imports screen
# (or POST /api/catalog/admin/import-runs) to load the sample SKUs.
#
# Image builds are bounded (compose would otherwise build all 19 images in parallel and OOM a small Docker VM):
#   PARALLEL=2  concurrent image builds (default 2; CI's 16 GB runner sets 4)
#   MIN_GIB=8   Docker VM memory required by the preflight (default 8)
#
# Bare-run dev (scripts/run-all.sh + docker-compose.infra.yml) is unaffected.
set -euo pipefail
cd "$(dirname "$0")/.."

MODE=reuse
ENV=dev
while [ $# -gt 0 ]; do
  case "$1" in
    --fresh) MODE=fresh ;;
    --reuse) MODE=reuse ;;
    --env)   ENV="${2:-}"; shift ;;
    --env=*) ENV="${1#*=}" ;;
    -h|--help) grep '^#' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
    *) echo "unknown arg: $1" >&2; exit 1 ;;
  esac
  shift
done
[ "$ENV" = dev ] || [ "$ENV" = prod ] || { echo "--env must be dev or prod" >&2; exit 1; }

export ENV
# Release identity (ADR-0064): compose passes these as build args (x-release-args) so every image — and every
# span/metric/log its service emits — carries the commit it was built from. Caller-set values win.
source scripts/lib/release.sh
GIT_SHA="${GIT_SHA:-$(release_revision)}"
VERSION="$(release_version)"
export GIT_SHA VERSION
source scripts/lib/preflight.sh
source scripts/lib/client-ip.sh
COMPOSE=(-f docker-compose.yml)
# The storefront signs each shopper's address for the gateway's rate limiter (ADR-0081). dev: the committed dev key the
# Development gateway/admin/supplier portal default to; prod: a fresh key below, injected everywhere by the prod overlay.
export CLIENT_IP_SIGNING_KEY="$(client_ip_signing_key)"

if [ "$ENV" = prod ]; then
  command -v openssl >/dev/null 2>&1 || { echo "openssl required for --env prod" >&2; exit 1; }
  echo ">> minting a fresh ES256 keypair (BL-11 gate is enforced in prod)"
  PRIV="$(openssl ecparam -name prime256v1 -genkey -noout 2>/dev/null | openssl pkcs8 -topk8 -nocrypt 2>/dev/null)"
  PUB="$(printf '%s' "$PRIV" | openssl ec -pubout 2>/dev/null)"
  export INTERNAL_AUTH_PRIVATE_KEY="$PRIV"
  export INTERNAL_AUTH_PUBLIC_KEY="$PUB"
  export INTERNAL_AUTH_ADMIN_PASSWORD="$(openssl rand -base64 24 | tr '+/' '-_' | tr -d '=')"
  export CLIENT_IP_SIGNING_KEY="$(openssl rand -base64 32 | tr '+/' '-_' | tr -d '=')"
  export STOREFRONT_ACCESS_SIGNING_KEY="$(openssl rand -base64 32 | tr '+/' '-_' | tr -d '=')" # ADR-0083 (Catalog + Ordering)
  export MFA_SECRET_KEY="$(openssl rand -base64 32 | tr '+/' '-_' | tr -d '=')" # ADR-0085 (Identity: TOTP secrets at rest)
  # The admin console's allowlist fails closed outside Development (ADR-0084). Default: this machine + private networks
  # (Docker publishes :5200 from its bridge). On a real host set ADMIN_ALLOWED_IPS to the operators' IPs/CIDRs.
  export ADMIN_ALLOWED_IPS="${ADMIN_ALLOWED_IPS:-127.0.0.1,::1,10.0.0.0/8,172.16.0.0/12,192.168.0.0/16}"
  printf 'ASPNETCORE_ENVIRONMENT=Production\nOTEL_RESOURCE_ATTRIBUTES=deployment.environment.name=prod\n' > deploy/.env.prod
  COMPOSE+=(-f docker-compose.prod.yml)
fi

DB=(-f docker-compose.db.yml)

if [ "$MODE" = fresh ]; then
  echo ">> FRESH: resetting the external Postgres (init SQL + migrations will re-run)"
  docker compose "${DB[@]}" down -v --remove-orphans || true
  docker compose "${COMPOSE[@]}" down --remove-orphans || true
fi

require_docker
require_docker_memory "${MIN_GIB:-8}"

echo ">> starting the external Postgres instance"
docker compose "${DB[@]}" up -d
for _ in $(seq 1 60); do
  [ "$(docker inspect -f '{{.State.Health.Status}}' 3commerce-postgres 2>/dev/null)" = "healthy" ] && break
  sleep 2
done

echo ">> launching ($MODE, env=$ENV) — building images (PARALLEL=${PARALLEL:-2}), then starting"
docker compose --parallel "${PARALLEL:-2}" "${COMPOSE[@]}" build
docker compose "${COMPOSE[@]}" up -d

cat <<EOF

>> stack up. Endpoints:
   gateway     http://localhost:8080
   storefront  http://localhost:3000
   admin       http://localhost:5200
$([ "$ENV" = prod ] && printf '   admin password: %s\n' "$INTERNAL_AUTH_ADMIN_PASSWORD")
>> catalog is empty on a fresh launch — seed via the admin Imports screen, or:
   curl -X POST http://localhost:8080/api/catalog/admin/import-runs   (admin session required)
>> external Postgres persists across launches; reset it with: docker compose ${DB[*]} down -v
>> tear down app:  docker compose ${COMPOSE[*]} down
EOF
