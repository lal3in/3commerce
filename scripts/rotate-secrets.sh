#!/usr/bin/env bash
#
# rotate-secrets.sh — generate per-environment secrets for 3commerce (BL-11).
#
# The repo ships DEV-ONLY secrets (the ES256 internal-claims keypair, the seed-admin
# password) so local dev works with zero setup. Every non-Development environment MUST
# supply its own — the Gateway and services refuse to boot with the committed dev key
# (see docs/ops/secrets.md). By default this prints ready-to-paste environment variables; it does
# NOT write any files or touch a secret store.
#
# Usage: scripts/rotate-secrets.sh [environment-name]          print a fresh set (secret manager / Helm)
#        scripts/rotate-secrets.sh --launch-env                 ROTATE the containerized prod stack's saved set
#                                                               (deploy/.secrets.prod, PROD_SECRETS_FILE overrides)
#        scripts/rotate-secrets.sh --launch-env --drop-previous-mfa
#                                                               finish an MFA key rotation (after Identity restarted)
#
# --launch-env: launch.sh --env prod reuses its saved key set on every --reuse launch (audit C5); this is the one
# way to replace it while keeping the data. Every key is new EXCEPT that the old MFA key moves to
# MFA_PREVIOUS_SECRET_KEYS, so Identity can still open the TOTP secrets sealed with it and re-seals them all on its
# next start (log event 4125 MfaSecretsSealed). Then: scripts/launch.sh --reuse --env prod (sessions end — new
# ES256 key — and password-store/preview links and signed client IPs are re-issued), check the log, and drop the
# old key with --drop-previous-mfa + another --reuse launch.
#
set -euo pipefail
cd "$(dirname "$0")/.."
source scripts/lib/prod-secrets.sh

if [[ "${1:-}" == "--launch-env" ]]; then
  [[ -f "$PROD_SECRETS_FILE" ]] || { echo "rotate-secrets: no saved set at $PROD_SECRETS_FILE — 'scripts/launch.sh --env prod' mints one on its first run." >&2; exit 1; }
  prod_secrets_load "$PROD_SECRETS_FILE"
  cp -p "$PROD_SECRETS_FILE" "$PROD_SECRETS_FILE.bak"
  if [[ "${2:-}" == "--drop-previous-mfa" ]]; then
    [[ -n "$MFA_PREVIOUS_SECRET_KEYS" ]] || { echo "rotate-secrets: no previous MFA key in $PROD_SECRETS_FILE — nothing to drop."; exit 0; }
    MFA_PREVIOUS_SECRET_KEYS=""
    prod_secrets_write "$PROD_SECRETS_FILE"
    echo "rotate-secrets: dropped the previous MFA key from $PROD_SECRETS_FILE (old copy: $PROD_SECRETS_FILE.bak)."
    echo "  Only do this after Identity logged MfaSecretsSealed (4125). Apply: scripts/launch.sh --reuse --env prod"
    exit 0
  fi
  [[ -z "${2:-}" ]] || { echo "usage: $0 --launch-env [--drop-previous-mfa]" >&2; exit 2; }
  old_mfa="$MFA_SECRET_KEY"
  MFA_PREVIOUS_SECRET_KEYS="$old_mfa${MFA_PREVIOUS_SECRET_KEYS:+,$MFA_PREVIOUS_SECRET_KEYS}"
  prod_secrets_mint
  prod_secrets_write "$PROD_SECRETS_FILE"
  echo "rotate-secrets: rotated every key in $PROD_SECRETS_FILE (old copy: $PROD_SECRETS_FILE.bak — delete it once the relaunch is healthy)."
  echo "  The old MFA key is kept as MFA_PREVIOUS_SECRET_KEYS. Next:"
  echo "  1. scripts/launch.sh --reuse --env prod     (every session ends; Identity re-seals TOTP secrets — log event 4125)"
  echo "  2. scripts/rotate-secrets.sh --launch-env --drop-previous-mfa && scripts/launch.sh --reuse --env prod"
  echo "  The RabbitMQ and Grafana admin passwords rotated too: launch.sh --reuse re-syncs the broker account (and deletes guest)."
  echo "  New admin password (only used by a FRESH database's seed): $INTERNAL_AUTH_ADMIN_PASSWORD"
  exit 0
fi

ENV_NAME="${1:-production}"
[[ "$ENV_NAME" != --* ]] || { echo "usage: $0 [environment-name] | --launch-env [--drop-previous-mfa]" >&2; exit 2; }

prod_secrets_mint
PRIVATE_PEM="$INTERNAL_AUTH_PRIVATE_KEY"      # ES256 (P-256), PKCS#8 private + SubjectPublicKeyInfo public, PEM
PUBLIC_PEM="$INTERNAL_AUTH_PUBLIC_KEY"
ADMIN_PASSWORD="$INTERNAL_AUTH_ADMIN_PASSWORD"
CLIENT_IP_KEY="$CLIENT_IP_SIGNING_KEY"        # ADR-0081: storefront / Admin / Supplier Portal sign the client's address
SF_ACCESS_KEY="$STOREFRONT_ACCESS_SIGNING_KEY" # ADR-0083: Catalog mints and verifies, Ordering verifies
MFA_KEY="$MFA_SECRET_KEY"                      # ADR-0085: Identity seals every enrolled authenticator secret (AES-256-GCM)

# Collapse PEMs to single-line \n form for env vars / JSON.
to_oneline() { awk 'BEGIN{ORS="\\n"} {print}' <<<"$1" | sed 's/\\n$//'; }

cat <<EOF
# ---------------------------------------------------------------------------
# 3commerce secrets for environment: ${ENV_NAME}
# Generated $(date -u +%Y-%m-%dT%H:%M:%SZ). Store these in your secret manager;
# do NOT commit them. Inject as environment variables (double-underscore = nesting).
# ---------------------------------------------------------------------------

# Gateway only — holds the private key, mints internal-claims JWTs.
InternalAuth__PrivateKey="$(to_oneline "$PRIVATE_PEM")"

# Every service — verifies internal-claims JWTs with the public key.
InternalAuth__PublicKey="$(to_oneline "$PUBLIC_PEM")"

# Identity — initial admin (the in-app DevAdminSeeder only runs in Development;
# for real environments create the admin via your provisioning flow with this value).
Identity__SeedAdmin__Password="${ADMIN_PASSWORD}"

# Gateway, Admin, Supplier Portal (ClientIp__SigningKey) AND the storefront (CLIENT_IP_SIGNING_KEY) — one shared key
# (ADR-0081). Without it every shopper shares the storefront server's auth rate-limit window.
ClientIp__SigningKey="${CLIENT_IP_KEY}"
CLIENT_IP_SIGNING_KEY="${CLIENT_IP_KEY}"

# Catalog AND Ordering — one shared key (ADR-0083). Without it password-protected and preview-only storefronts stay
# closed; rotating it signs every shopper out of every password store and voids open preview links.
StorefrontAccess__SigningKey="${SF_ACCESS_KEY}"

# Identity only (ADR-0085). ROTATING: keep the OLD value in Mfa__PreviousSecretKeys (comma-separated) until Identity has
# restarted once — its startup pass re-seals every stored TOTP secret with the new key; drop the old one after that.
# Losing the key without that step locks every enrolled user out of MFA (they would have to re-enrol).
Mfa__SecretKey="${MFA_KEY}"

# Reminder: also rotate the Postgres / RabbitMQ credentials in your ConnectionStrings.
EOF
