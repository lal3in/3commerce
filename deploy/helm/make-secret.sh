#!/usr/bin/env bash
#
# make-secret.sh — emit a Kubernetes Secret with a fresh ES256 keypair (+ the client-IP signing key) for a prod-mode
# Helm deploy (satisfies the BL-11 DevSecretGuard). base64 `data` preserves PEM newlines.
#
#   deploy/helm/make-secret.sh | kubectl apply -f -
#   helm install 3commerce deploy/helm/3commerce -f deploy/helm/3commerce/values-prod.yaml \
#     --set image.tag=<sha> --set postgres.externalHost=<host>   (docs/ops/helm-deploy.md)
#
#   deploy/helm/make-secret.sh --db [name]   ALSO emits the per-service DB role passwords Secret (audit C4,
#     3commerce-db-passwords, key = service name) and the matching ALTER ROLE statements: written to $DB_ROLES_SQL
#     (mode 600) when set, else printed on stderr. Run them on the database (the roles come from
#     infra/postgres/init-databases.sql or your managed-DB provisioning) BEFORE the helm install/upgrade.
#     values-prod.yaml requires this Secret (database.passwordsSecret) — the render fails without it.
#
#   The RabbitMQ account Secret (audit E6, `3commerce-rabbitmq`: username + password; values-prod.yaml requires it —
#   rabbitmq.credentialsSecret) is ALWAYS emitted as a third document; override the name with RABBITMQ_SECRET_NAME. A broker
#   whose PVC already holds the guest user keeps it (RABBITMQ_DEFAULT_* only seed a fresh volume): after applying, run
#   kubectl exec deploy/rabbitmq -- rabbitmqctl add_user/change_password … then delete_user guest (docs/ops/helm-deploy.md).
set -euo pipefail
WITH_DB=0
if [ "${1:-}" = "--db" ]; then WITH_DB=1; shift; fi
NAME="${1:-3commerce-secrets}"
DB_SECRET="${DB_SECRET_NAME:-3commerce-db-passwords}"
SERVICES="identity catalog entity ordering payments fulfillment support marketing pricing audit workflow entitlement usage"
command -v openssl >/dev/null 2>&1 || { echo "openssl required" >&2; exit 1; }

PRIV="$(openssl ecparam -name prime256v1 -genkey -noout 2>/dev/null | openssl pkcs8 -topk8 -nocrypt 2>/dev/null)"
PUB="$(printf '%s' "$PRIV" | openssl ec -pubout 2>/dev/null)"
ADMIN="$(openssl rand -base64 24 | tr '+/' '-_' | tr -d '=')"
CLIENT_IP="$(openssl rand -base64 32 | tr '+/' '-_' | tr -d '=')"   # ADR-0081: storefront/portals ↔ gateway client-IP HMAC
SF_ACCESS="$(openssl rand -base64 32 | tr '+/' '-_' | tr -d '=')"   # ADR-0083: Catalog ↔ Ordering storefront access tokens
MFA_KEY="$(openssl rand -base64 32 | tr '+/' '-_' | tr -d '=')"     # ADR-0085: Identity seals TOTP secrets at rest
b64() { printf '%s' "$1" | base64 | tr -d '\n'; }

cat <<EOF
apiVersion: v1
kind: Secret
metadata:
  name: ${NAME}
type: Opaque
data:
  InternalAuth__PrivateKey: $(b64 "$PRIV")
  InternalAuth__PublicKey: $(b64 "$PUB")
  Identity__SeedAdmin__Password: $(b64 "$ADMIN")
  ClientIp__SigningKey: $(b64 "$CLIENT_IP")
  StorefrontAccess__SigningKey: $(b64 "$SF_ACCESS")
  Mfa__SecretKey: $(b64 "$MFA_KEY")
EOF

echo "# admin password (store it): ${ADMIN}" >&2

RMQ_SECRET="${RABBITMQ_SECRET_NAME:-3commerce-rabbitmq}"
RMQ_PW="$(openssl rand -hex 24)"   # hex only: it sits inside an amqp:// URL
echo "---"
printf 'apiVersion: v1\nkind: Secret\nmetadata:\n  name: %s\ntype: Opaque\ndata:\n  username: %s\n  password: %s\n' \
  "$RMQ_SECRET" "$(b64 3commerce)" "$(b64 "$RMQ_PW")"

if [ "$WITH_DB" = 1 ]; then
  SQL=""
  echo "---"
  printf 'apiVersion: v1\nkind: Secret\nmetadata:\n  name: %s\ntype: Opaque\ndata:\n' "$DB_SECRET"
  for svc in $SERVICES; do
    PW="$(openssl rand -hex 24)"   # hex only: it sits inside a ';'-separated connection string
    printf '  %s: %s\n' "$svc" "$(b64 "$PW")"
    SQL+="ALTER ROLE ${svc}_svc PASSWORD '${PW}';"$'\n'
  done
  if [ -n "${DB_ROLES_SQL:-}" ]; then
    ( umask 077; printf '%s' "$SQL" >"$DB_ROLES_SQL" )
    echo "# role passwords SQL written to ${DB_ROLES_SQL} (mode 600) — run it on the database, then delete it" >&2
  else
    echo "# --- run on the database (then discard) ---" >&2
    printf '%s' "$SQL" >&2
  fi
fi
