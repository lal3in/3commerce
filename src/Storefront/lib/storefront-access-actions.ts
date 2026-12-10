"use server";

import { cookies } from "next/headers";
import { revalidatePath } from "next/cache";
import { clientIpHeaders, GATEWAY_URL } from "./gateway";
import { privateCookie } from "./cookie-options";
import { storefrontAccessCookieName, tokenStorefrontId } from "./storefront-access";

/** What the password page shows after a try; `error` is a key under `storefrontAccess.errors` (i18n). */
export type UnlockState = { ok?: boolean; error?: "required" | "wrong" | "tooMany" | "unavailable" };

const GUID = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;

/**
 * The storefront password gate (ADR-0083): sends the shopper's password to Catalog (through the gateway, whose auth
 * window rate-limits it per client — ADR-0081, hence the signed client IP), and on success keeps the returned access
 * token in an HttpOnly, Secure (outside local dev, ADR-0082), per-store cookie that expires with the token.
 */
export async function unlockStorefront(_prev: UnlockState, formData: FormData): Promise<UnlockState> {
  const storefrontId = String(formData.get("storefrontId") ?? "");
  const password = String(formData.get("password") ?? "");
  if (!GUID.test(storefrontId) || password.length === 0) return { error: "required" };

  const response = await fetch(`${GATEWAY_URL}/api/catalog/storefronts/${storefrontId}/access`, {
    method: "POST",
    headers: { "content-type": "application/json", ...(await clientIpHeaders()) },
    body: JSON.stringify({ password }),
    cache: "no-store",
  });
  if (response.status === 429) return { error: "tooMany" };
  if (response.status === 401) return { error: "wrong" };
  if (!response.ok) return { error: "unavailable" };

  const body = (await response.json()) as { token?: string; expiresAt?: string };
  const token = body.token ?? "";
  const tokenStore = tokenStorefrontId(token);
  if (!tokenStore || tokenStore !== storefrontId.replace(/-/g, "").toLowerCase()) return { error: "unavailable" };

  const expires = body.expiresAt ? new Date(body.expiresAt) : undefined;
  (await cookies()).set(storefrontAccessCookieName(storefrontId), token, { ...privateCookie(), expires });
  revalidatePath("/", "layout");
  return { ok: true };
}
