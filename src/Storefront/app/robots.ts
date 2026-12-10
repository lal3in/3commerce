import type { MetadataRoute } from "next";
import { isPrivateStorefront, siteUrl } from "@/lib/seo";
import { resolveStorefrontGate } from "@/lib/storefront-context";

// robots.txt (mt5_8). GOTCHA: a private storefront is fully disallowed (noindex). Otherwise crawlers
// may index public pages but not account/cart/checkout/api surfaces. ADR-0083: a store that is not open to everyone —
// a password-protected one, or one only reachable by an access token — is disallowed too; a hidden store answers like an
// unknown host, so its robots.txt says nothing about it.
export default async function robots(): Promise<MetadataRoute.Robots> {
  const base = siteUrl();

  if (isPrivateStorefront() || !(await indexable())) {
    return { rules: { userAgent: "*", disallow: "/" } };
  }

  return {
    rules: { userAgent: "*", allow: "/", disallow: ["/account", "/cart", "/checkout", "/api", "/preview"] },
    sitemap: `${base}/sitemap.xml`,
  };
}

// No storefront context (an unmapped host) keeps the old behaviour; a resolved store must be indexable.
async function indexable(): Promise<boolean> {
  try {
    const gate = await resolveStorefrontGate();
    if (gate.status === "password") return false;
    return gate.status === "hidden" || gate.config.indexable;
  } catch {
    return true;
  }
}
