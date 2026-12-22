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
#   --env prod generated keys are injected and the BL-11 secret gate is enforced (the services refuse the
#             committed dev keys). The keys (ES256 keypair, admin password, client-IP, storefront-access and
#             MFA keys) are kept in deploy/.secrets.prod (git-ignored, mode 600; PROD_SECRETS_FILE overrides):
#             minted on the first prod launch and on --fresh (which drops the data they protect), REUSED on
#             --reuse — so a relaunch keeps sessions, enrolled MFA and signed links working. Rotate them only
#             with scripts/rotate-secrets.sh --launch-env (scripts/lib/prod-secrets.sh, docs/ops/secrets.md).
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
source scripts/lib/prod-secrets.sh
COMPOSE=(-f docker-compose.yml)
# The storefront signs each shopper's address for the gateway's rate limiter (ADR-0081). dev: the committed dev key the
# Development gateway/admin/supplier portal default to; prod: the saved prod key set below, injected by the prod overlay.
export CLIENT_IP_SIGNING_KEY="$(client_ip_signing_key)"

if [ "$ENV" = prod ]; then
  command -v openssl >/dev/null 2>&1 || { echo "openssl required for --env prod" >&2; exit 1; }
  # BL-11: the services refuse the committed dev keys outside Development. Keys persist across --reuse (audit C5):
  # a new MFA key would make every enrolled authenticator unreadable, a new ES256 key ends every session.
  prod_secrets_ensure "$MODE" || exit 1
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
if [ "$ENV" = prod ]; then
  # The broker account is real in prod (audit E6): RABBITMQ_DEFAULT_* only apply to a fresh volume, so bring the broker up
  # first and sync an existing one — idempotent: (re)set the account, give it the vhost, delete the dev guest user.
  docker compose "${COMPOSE[@]}" up -d rabbitmq
  for _ in $(seq 1 60); do
    [ "$(docker inspect -f '{{.State.Health.Status}}' 3commerce-rabbitmq 2>/dev/null)" = "healthy" ] && break
    sleep 2
  done
  RMQ_USER="${RABBITMQ_USER:-3commerce}"
  docker exec 3commerce-rabbitmq rabbitmqctl add_user "$RMQ_USER" "$RABBITMQ_PASSWORD" >/dev/null 2>&1 \
    || docker exec 3commerce-rabbitmq rabbitmqctl change_password "$RMQ_USER" "$RABBITMQ_PASSWORD" >/dev/null
  docker exec 3commerce-rabbitmq rabbitmqctl set_permissions -p / "$RMQ_USER" ".*" ".*" ".*" >/dev/null
  docker exec 3commerce-rabbitmq rabbitmqctl set_user_tags "$RMQ_USER" administrator >/dev/null
  docker exec 3commerce-rabbitmq rabbitmqctl delete_user guest >/dev/null 2>&1 || true
fi
docker compose "${COMPOSE[@]}" up -d

cat <<EOF

>> stack up. Endpoints:
   gateway     http://localhost:8080
   storefront  http://localhost:3000
   admin       http://localhost:5200
$([ "$ENV" = prod ] && printf '   admin password: %s\n   grafana (127.0.0.1:3001, observability profile) admin password: in deploy/.secrets.prod (GRAFANA_ADMIN_PASSWORD)\n' "$INTERNAL_AUTH_ADMIN_PASSWORD")
>> catalog is empty on a fresh launch — seed via the admin Imports screen, or:
   curl -X POST http://localhost:8080/api/catalog/admin/import-runs   (admin session required)
>> external Postgres persists across launches; reset it with: docker compose ${DB[*]} down -v
>> tear down app:  docker compose ${COMPOSE[*]} down
EOF
