# The storefront → gateway client-IP signing key (ADR-0081). The storefront's server actions call the gateway from the
# storefront server, so they forward the shopper's address as an HMAC-signed pair; the gateway trusts it only with
# the key it shares with the storefront (ClientIp:SigningKey ↔ CLIENT_IP_SIGNING_KEY).
#
# Development: the gateway, Admin and Supplier Portal default to the committed DEV-ONLY key below
# (TrustedClientIp.DevSigningKey — pinned equal by the gateway's ClientIpSignatureTests); the bare-run and compose
# storefront get it from here. Any other environment ignores this key and needs its own (launch.sh --env prod
# generates one; Helm reads ClientIp__SigningKey from the deploy secret, deploy/helm/make-secret.sh).
#
# Sourced by dev-up.sh, e2e-verify.sh and launch.sh.

DEV_CLIENT_IP_SIGNING_KEY="dev-only-client-ip-X-5hzQiWDI48myRC9ibb-pPKpNtJxhh7V7vi9DHjPQE"

# The key to hand the storefront: an explicit CLIENT_IP_SIGNING_KEY wins (`-`: an explicitly empty one turns signing off).
client_ip_signing_key() { printf '%s' "${CLIENT_IP_SIGNING_KEY-$DEV_CLIENT_IP_SIGNING_KEY}"; }
