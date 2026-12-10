import { cookies } from "next/headers";

/**
 * Storefront access tokens (ADR-0083, audit B4): the proof that this shopper may see a non-public storefront — a
 * Password store whose password they entered, or any store opened by an operator's preview link. Catalog mints the token
 * (HMAC-signed, so a browser can't forge one); we keep it in an HttpOnly cookie PER STORE and forward every one we hold
 * as `X-3C-Storefront-Access` on each server-side gateway call, where Catalog and Ordering verify it. The browser never
 * sees the token (HttpOnly), and the storefront needs no key of its own.
 */

export const STOREFRONT_ACCESS_HEADER = "X-3C-Storefront-Access";
export const STOREFRONT_ACCESS_COOKIE_PREFIX = "3c_sfa_";

/** At most this many tokens are forwarded — the services read no more (StorefrontAccessToken.MaxTokensPerRequest). */
const MAX_TOKENS = 8;

const TOKEN_SHAPE = /^sfa1\.([0-9a-f]{32})\.[pv]\.\d{1,12}\.[A-Za-z0-9-]{1,64}\.[A-Za-z0-9_-]{20,100}$/;

/** The cookie a store's token lives in: `3c_sfa_<storefront id, 32 hex>`. */
export function storefrontAccessCookieName(storefrontId: string): string {
  return STOREFRONT_ACCESS_COOKIE_PREFIX + storefrontId.replace(/-/g, "").toLowerCase();
}

/**
 * The store a token names, read WITHOUT verifying it (only the services can) — just to pick its cookie. Null for anything
 * that is not token-shaped, so a crafted value can't choose an odd cookie name.
 */
export function tokenStorefrontId(token: string): string | null {
  const match = TOKEN_SHAPE.exec(token);
  return match ? match[1] : null;
}

/** The token's expiry (unix seconds in its 4th segment), for the cookie's lifetime. */
export function tokenExpiresAt(token: string): Date | null {
  const seconds = Number(token.split(".")[3]);
  return Number.isFinite(seconds) && seconds > 0 ? new Date(seconds * 1000) : null;
}

/** The header carrying every access token this shopper holds (comma-separated), or nothing. Server-side only. */
export async function storefrontAccessHeaders(): Promise<Record<string, string>> {
  let store: Awaited<ReturnType<typeof cookies>>;
  try {
    store = await cookies();
  } catch {
    return {}; // no request scope (build time)
  }
  const tokens = store
    .getAll()
    .filter((cookie) => cookie.name.startsWith(STOREFRONT_ACCESS_COOKIE_PREFIX) && TOKEN_SHAPE.test(cookie.value))
    .slice(0, MAX_TOKENS)
    .map((cookie) => cookie.value);
  return tokens.length ? { [STOREFRONT_ACCESS_HEADER]: tokens.join(",") } : {};
}
