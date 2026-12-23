import { crawlableStorefront, indexXml, PRODUCTS_PER_SITEMAP, productCount, xmlResponse } from "@/lib/sitemap";
import { siteUrl } from "@/lib/seo";

// Sitemap index (E14): the pages sitemap + one product sitemap per PRODUCTS_PER_SITEMAP Active, Public products. A
// non-crawlable store (private, password, non-public) gets an empty index (B4). Catalog failures degrade to pages only.
export async function GET(): Promise<Response> {
  const storefront = await crawlableStorefront();
  if (!storefront) return xmlResponse(indexXml([]));

  const base = siteUrl();
  const locs = [`${base}/sitemap-pages.xml`];
  try {
    const pages = Math.ceil((await productCount(storefront)) / PRODUCTS_PER_SITEMAP);
    for (let n = 1; n <= pages; n++) locs.push(`${base}/sitemap-products/${n}`);
  } catch {
    /* catalog unavailable: the pages sitemap still helps */
  }
  return xmlResponse(indexXml(locs));
}
