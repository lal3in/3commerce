// Sitemap helpers (E14). The sitemap is a sitemap INDEX (/sitemap.xml) pointing at a pages sitemap and N product sitemaps of
// PRODUCTS_PER_SITEMAP URLs each, so every Active + Public product is listed (the old single sitemap stopped at 200) with its
// real last-change time. A store that is not open to everyone lists nothing at all (ADR-0083, B4).

import { searchProducts, type StorefrontConfig } from "@/lib/gateway";
import { resolveStorefrontGate } from "@/lib/storefront-context";
import { isPrivateStorefront, siteUrl } from "@/lib/seo";

/** Protocol maximum is 50,000; 1,000 keeps each response (10 catalog calls of 100) quick and cacheable. */
export const PRODUCTS_PER_SITEMAP = 1000;
/** The Catalog clamps pageSize to 100. */
const CATALOG_PAGE = 100;

export function xmlEscape(value: string): string {
  return value.replace(/[<>&'"]/g, (c) => ({ "<": "&lt;", ">": "&gt;", "&": "&amp;", "'": "&apos;", '"': "&quot;" })[c] ?? c);
}

/** The storefront whose catalog may be crawled, or null: private env, password/hidden/non-indexable store, or no store. */
export async function crawlableStorefront(): Promise<StorefrontConfig | null> {
  if (isPrivateStorefront()) return null;
  try {
    const gate = await resolveStorefrontGate();
    return gate.status === "open" && gate.config.indexable ? gate.config : null;
  } catch {
    return null;
  }
}

export async function productCount(storefront: StorefrontConfig): Promise<number> {
  const { total } = await searchProducts({ pageSize: 1, currency: storefront.currency, storefrontId: storefront.id });
  return total;
}

export type SitemapEntry = { loc: string; lastmod?: string | null; changefreq?: string; priority?: number };

/** The product URLs of sitemap number `page` (1-based). */
export async function productEntries(storefront: StorefrontConfig, page: number): Promise<SitemapEntry[]> {
  const base = siteUrl();
  const firstCatalogPage = ((page - 1) * PRODUCTS_PER_SITEMAP) / CATALOG_PAGE + 1;
  const calls = PRODUCTS_PER_SITEMAP / CATALOG_PAGE;
  const entries: SitemapEntry[] = [];
  for (let i = 0; i < calls; i++) {
    const { hits } = await searchProducts({
      page: firstCatalogPage + i,
      pageSize: CATALOG_PAGE,
      currency: storefront.currency,
      storefrontId: storefront.id,
    });
    for (const hit of hits) {
      entries.push({ loc: `${base}/products/${hit.slug}`, lastmod: hit.updatedAt, changefreq: "weekly", priority: 0.6 });
    }
    if (hits.length < CATALOG_PAGE) break;
  }
  return entries;
}

export function urlsetXml(entries: SitemapEntry[]): string {
  const body = entries
    .map(
      (e) =>
        `<url><loc>${xmlEscape(e.loc)}</loc>` +
        (e.lastmod ? `<lastmod>${xmlEscape(new Date(e.lastmod).toISOString())}</lastmod>` : "") +
        (e.changefreq ? `<changefreq>${e.changefreq}</changefreq>` : "") +
        (e.priority !== undefined ? `<priority>${e.priority}</priority>` : "") +
        `</url>`,
    )
    .join("");
  return `<?xml version="1.0" encoding="UTF-8"?><urlset xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">${body}</urlset>`;
}

export function indexXml(locs: string[]): string {
  const body = locs.map((loc) => `<sitemap><loc>${xmlEscape(loc)}</loc></sitemap>`).join("");
  return `<?xml version="1.0" encoding="UTF-8"?><sitemapindex xmlns="http://www.sitemaps.org/schemas/sitemap/0.9">${body}</sitemapindex>`;
}

export function xmlResponse(xml: string): Response {
  return new Response(xml, {
    headers: { "Content-Type": "application/xml; charset=utf-8", "Cache-Control": "public, max-age=0, s-maxage=3600" },
  });
}
