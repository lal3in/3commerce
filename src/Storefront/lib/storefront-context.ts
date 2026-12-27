import { cache } from "react";
import { cookies, headers } from "next/headers";
import { getStorefrontGate, type StorefrontConfig, type StorefrontGate } from "@/lib/gateway";

const STOREFRONT_COOKIE = "3c_storefront";

/**
 * Resolve the active storefront for this request (rev_5 / F5), and whether this shopper may see it (ADR-0083). Order:
 *  1. `3c_storefront` cookie — set by proxy.ts (Next middleware) when the shopper enters a /{slug} landing page
 *     (the local-dev / path-slug flow).
 *  2. Request Host — production, where each storefront has its own domain (the same map the
 *     gateway's DomainResolutionMiddleware uses).
 *  3. STOREFRONT_SLUG env — single-storefront deployments / local override.
 * The first store that is open, or password-protected (its password page), wins; a hidden one (private, a preview
 * without its link, unknown) counts as no match, exactly like an unknown slug or host.
 * Cached per request so every component in the tree shares one lookup.
 */
export const resolveStorefrontGate = cache(async (): Promise<StorefrontGate> => {
  const cookieStore = await cookies();
  const slug = cookieStore.get(STOREFRONT_COOKIE)?.value;
  if (slug) {
    const bySlug = await getStorefrontGate({ slug });
    if (bySlug.status !== "hidden") return bySlug;
  }

  const headerStore = await headers();
  const host = headerStore.get("host");
  if (host) {
    const byHost = await getStorefrontGate({ host: host.split(":")[0] });
    if (byHost.status !== "hidden") return byHost;
  }

  if (process.env.STOREFRONT_SLUG) {
    return getStorefrontGate({ slug: process.env.STOREFRONT_SLUG });
  }

  return { status: "hidden" };
});

/**
 * The active storefront's config when this shopper may see it. Null = no storefront context: routes fall back to
 * base-currency behavior, exactly as before — and a password-protected store's pages render its password page instead
 * (app/layout.tsx), so nothing of it shows until it is unlocked.
 */
export const resolveStorefront = cache(async (): Promise<StorefrontConfig | null> => {
  const gate = await resolveStorefrontGate();
  return gate.status === "open" ? gate.config : null;
});
