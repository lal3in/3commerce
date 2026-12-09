import { createHmac } from "node:crypto";
import { isIP } from "node:net";

/**
 * The shopper's IP, carried from the storefront server to the gateway (ADR-0081, audit F-H). Server actions and
 * server components call the gateway from THIS server, so without it every shopper shares the storefront's address —
 * one auth rate-limit window (30/min) for the whole store, which anyone could exhaust to lock everyone out.
 *
 * The gateway trusts the address only with a valid HMAC from the key it shares with the storefront
 * (CLIENT_IP_SIGNING_KEY ↔ ClientIp:SigningKey), so a browser can't forge it. The .NET signer/verifier is
 * src/BuildingBlocks/Observability/ClientIp/TrustedClientIp.cs; both are pinned to one test vector.
 *
 * Pure functions only — the request-bound part (reading next/headers) is `clientIpHeaders` in lib/gateway.ts.
 */

export const CLIENT_IP_HEADER = "X-3C-Client-Ip";
export const CLIENT_IP_SIGNATURE_HEADER = "X-3C-Client-Ip-Signature";

/**
 * The client address from the X-Forwarded-For Next.js hands a request: the entry `trustedHops` from the right.
 *
 * Next.js sets X-Forwarded-For to the socket peer only when the request has none (`??=`), so the RIGHTMOST entry is
 * the socket peer for a direct connection, and each reverse proxy in front of the storefront (ingress, load
 * balancer) appends one more. `trustedHops` = how many such proxies there are (TRUSTED_PROXY_HOPS): entries to their
 * right are proxies, entries to their left are whatever the client claimed. With 0 hops (dev, compose — the
 * storefront directly exposed) a client that sends its own X-Forwarded-For is believed, because Next.js then drops
 * the socket address; the per-account window still applies. Production puts a proxy in front and sets the hop count.
 */
export function resolveClientIp(forwardedFor: string | null | undefined, trustedHops: number): string | null {
  const entries = (forwardedFor ?? "")
    .split(",")
    .map((e) => e.trim())
    .filter((e) => e.length > 0);
  if (entries.length === 0) return null;
  const hops = Number.isInteger(trustedHops) && trustedHops > 0 ? trustedHops : 0;
  const candidate = entries[Math.max(0, entries.length - 1 - hops)];
  return normalizeIp(candidate);
}

/** A bare IP from an X-Forwarded-For entry (drops `[v6]:port` / `v4:port` and the `::ffff:` IPv4 mapping), or null. */
export function normalizeIp(entry: string): string | null {
  let value = entry.trim();
  const bracketed = /^\[([^\]]+)\](?::\d+)?$/.exec(value);
  if (bracketed) value = bracketed[1];
  else if (/^\d{1,3}(\.\d{1,3}){3}:\d+$/.test(value)) value = value.slice(0, value.lastIndexOf(":"));
  if (/^::ffff:\d{1,3}(\.\d{1,3}){3}$/i.test(value)) value = value.slice("::ffff:".length);
  return isIP(value) ? value : null;
}

/**
 * The CLIENT_IP_SIGNATURE_HEADER value for `ip` at `nowSeconds`:
 * `<unix seconds>.<base64url(HMAC-SHA256(key, "<unix seconds>.<ip>"))>` — the MAC covers the header text as sent.
 */
export function signClientIp(ip: string, key: string, nowSeconds: number): string {
  const seconds = Math.floor(nowSeconds).toString();
  const mac = createHmac("sha256", key).update(`${seconds}.${ip}`).digest("base64url");
  return `${seconds}.${mac}`;
}

/** The two headers for the gateway, or none without an address or a key (the gateway then keys on this server). */
export function signedClientIpHeaders(
  ip: string | null,
  key: string | null | undefined,
  nowSeconds: number,
): Record<string, string> {
  if (!ip || !key) return {};
  return { [CLIENT_IP_HEADER]: ip, [CLIENT_IP_SIGNATURE_HEADER]: signClientIp(ip, key, nowSeconds) };
}
