import { NextResponse, type NextRequest } from "next/server";
import { privateCookie } from "@/lib/cookie-options";
import { storefrontAccessCookieName, tokenExpiresAt, tokenStorefrontId } from "@/lib/storefront-access";

// An operator's storefront preview link (ADR-0083): /preview/storefront?token=<preview token>&to=/<store path>. Keeps the
// token in the store's HttpOnly access cookie — Catalog and Ordering verify it on every call — and lands on the store.
// The token is only routed here, never trusted: a forged or expired one simply opens nothing.
export const dynamic = "force-dynamic";

// Only a same-site path: "/au" — never "//evil.example" or "/\evil.example" (an open redirect).
function landingPath(to: string | null): string {
  if (!to || !to.startsWith("/") || to.startsWith("//") || to.includes("\\")) return "/";
  try {
    return new URL(to, "http://local").pathname;
  } catch {
    return "/";
  }
}

export function GET(request: NextRequest) {
  const token = request.nextUrl.searchParams.get("token") ?? "";
  // A RELATIVE Location (RFC 9110): behind a proxy the server's own idea of its origin may be an internal address.
  const response = new NextResponse(null, {
    status: 303,
    headers: { Location: landingPath(request.nextUrl.searchParams.get("to")) },
  });
  // The link carries a credential: keep it out of referrers and indexes.
  response.headers.set("Referrer-Policy", "no-referrer");
  response.headers.set("X-Robots-Tag", "noindex, nofollow");
  const storefrontId = tokenStorefrontId(token);
  const expires = tokenExpiresAt(token);
  if (storefrontId && expires && expires.getTime() > Date.now()) {
    response.cookies.set(storefrontAccessCookieName(storefrontId), token, { ...privateCookie(), expires });
  }
  return response;
}
