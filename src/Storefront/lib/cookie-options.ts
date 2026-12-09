/**
 * Cookie flags for every cookie the storefront sets (audit B3 / F-G, ADR-0082).
 *
 * `Secure` is ON in a production build (NODE_ENV=production — `next start` / the standalone server) and OFF under
 * `next dev`, so plain-http local development keeps working. Browsers accept a Secure cookie from http://localhost,
 * so the production-mode e2e run (scripts/e2e-verify.sh, CI browser-e2e) exercises the real flag. COOKIE_SECURE
 * overrides the default either way ("true"/"false") — only for a deliberately plain-http deployment on a non-local
 * host, never as the production setting.
 *
 * SameSite=Lax everywhere: the session must survive a top-level navigation into the store (an email link), while
 * cross-site sub-requests and POSTs carry no cookies.
 */
export function secureCookies(): boolean {
  const override = (process.env.COOKIE_SECURE ?? "").trim().toLowerCase();
  if (override === "true") return true;
  if (override === "false") return false;
  return process.env.NODE_ENV === "production";
}

type CookieFlags = { httpOnly: boolean; sameSite: "lax"; secure: boolean; path: "/" };

/** HttpOnly cookie: the session, the cart key, guest details, the ship-to — nothing script on the page may read. */
export function privateCookie(): CookieFlags {
  return { httpOnly: true, sameSite: "lax", secure: secureCookies(), path: "/" };
}

/** Script-readable cookie: a display preference with no authority (the locale; the pinned storefront slug). */
export function preferenceCookie(): Omit<CookieFlags, "httpOnly"> & { httpOnly: false } {
  return { httpOnly: false, sameSite: "lax", secure: secureCookies(), path: "/" };
}
