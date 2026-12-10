#!/usr/bin/env bash
#
# make-secret.sh — emit a Kubernetes Secret with a fresh ES256 keypair (+ the client-IP signing key) for a prod-mode
# Helm deploy (satisfies the BL-11 DevSecretGuard). base64 `data` preserves PEM newlines.
#
#   deploy/helm/make-secret.sh | kubectl apply -f -
#   helm install 3commerce deploy/helm/3commerce -f deploy/helm/3commerce/values-prod.yaml \
#     --set image.tag=<sha> --set postgres.externalHost=<host>   (docs/ops/helm-deploy.md)
#
set -euo pipefail
NAME="${1:-3commerce-secrets}"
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
