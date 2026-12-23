import { NextResponse, type NextRequest } from "next/server";
import { preferenceCookie } from "./lib/cookie-options";
import { arrivedOverHttps, buildCsp, HSTS_VALUE, publicGatewayOrigins } from "./lib/security-headers";

// Entering a local storefront landing page (/{slug}) pins that storefront for the rest of the
// shopping session via a cookie — the main routes (home/search/PDP/cart/checkout) resolve their
// currency/tax context from it (lib/storefront-context.ts). Production domains resolve by Host
// instead; this cookie is the local-dev / path-slug path. Entering another slug switches it.
// Every top-level app route (app/<name>) that is NOT a storefront landing slug. A single-segment path
// that is one of these must never be mistaken for a storefront and pin the cookie — critically including
// "privacy" and "preview": Next.js PREFETCHES the in-viewport links (the consent banner links to /privacy),
// and a prefetch of /privacy would otherwise clobber the shopper's pinned storefront cookie with "privacy",
// blanking the catalog on the next navigation. "rum" is the browser-telemetry relay (POSTed on every page),
// "probe" the deliberate-error probe. Keep this in sync with the app/ route folders.
const RESERVED = new Set([
  "account", "api", "cart", "checkout", "login", "orders", "preview", "privacy", "probe", "products", "register", "rum",
  "search",
]);

export const STOREFRONT_COOKIE = "3c_storefront";

export function middleware(request: NextRequest) {
  const { pathname } = request.nextUrl;

  // Browser source maps are built for symbolication but never served publicly (next.config.ts). The postbuild
  // step already moves them out of the served directory; this is the second guard. `next dev` keeps its own.
  if (pathname.startsWith("/_next/")) {
    return process.env.NODE_ENV === "production" && pathname.endsWith(".map")
      ? new NextResponse(null, { status: 404 })
      : NextResponse.next();
  }

  // Content-Security-Policy with a fresh nonce per page (ADR-0082). The SAME header goes on the request, where Next.js
  // reads the nonce back and stamps it on its own scripts, and on the response, where the browser enforces it.
  const production = process.env.NODE_ENV === "production";
  const https = arrivedOverHttps(request.headers.get("x-forwarded-proto"), request.nextUrl.protocol);
  const nonce = btoa(crypto.randomUUID());
  const csp = buildCsp({ nonce, dev: !production, https, connectOrigins: publicGatewayOrigins() });
  const requestHeaders = new Headers(request.headers);
  requestHeaders.set("x-nonce", nonce);
  // The layout reads this to send the browser only the message namespaces this route's client components use.
  requestHeaders.set("x-pathname", pathname);
  requestHeaders.set("Content-Security-Policy", csp);

  const segments = pathname.split("/").filter(Boolean);
  const response = NextResponse.next({ request: { headers: requestHeaders } });
  response.headers.set("Content-Security-Policy", csp);
  // HSTS only from a production build reached over https (TLS terminated upstream) — never on plain-http dev, where
  // a cached policy for localhost would break every other local port.
  if (production && https) response.headers.set("Strict-Transport-Security", HSTS_VALUE);

  if (segments.length === 1) {
    const slug = segments[0].toLowerCase();
    if (!RESERVED.has(slug) && !slug.includes(".")) {
      response.cookies.set(STOREFRONT_COOKIE, slug, preferenceCookie());
    }
  }

  return response;
}

export const config = {
  // Page navigations (skipping Next internals, API routes and static files), plus source-map requests for the
  // production guard above.
  matcher: ["/((?!_next|api|.*\\..*).*)", "/_next/static/(.+\\.map)"],
};
