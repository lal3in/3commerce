import { crawlableStorefront, urlsetXml, xmlResponse } from "@/lib/sitemap";
import { siteUrl } from "@/lib/seo";

// The fixed public pages. Nothing is listed for a store that is not crawlable (B4).
export async function GET(): Promise<Response> {
  if (!(await crawlableStorefront())) return xmlResponse(urlsetXml([]));
  const base = siteUrl();
  return xmlResponse(
    urlsetXml([
      { loc: base, changefreq: "daily", priority: 1 },
      { loc: `${base}/search`, changefreq: "daily", priority: 0.8 },
    ]),
  );
}
