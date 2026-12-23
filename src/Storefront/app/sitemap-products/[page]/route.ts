import { crawlableStorefront, productEntries, urlsetXml, xmlResponse } from "@/lib/sitemap";

// Product sitemap number `page` (1-based): every Active + Public product with its real UpdatedAt as <lastmod> (E14).
export async function GET(_request: Request, { params }: { params: Promise<{ page: string }> }): Promise<Response> {
  const page = Number((await params).page);
  if (!Number.isInteger(page) || page < 1) return new Response("Not found", { status: 404 });
  const storefront = await crawlableStorefront();
  if (!storefront) return xmlResponse(urlsetXml([]));
  try {
    return xmlResponse(urlsetXml(await productEntries(storefront, page)));
  } catch {
    return new Response("Catalog unavailable", { status: 503 });
  }
}
