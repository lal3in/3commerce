import fs from "node:fs";
import path from "node:path";
import type { BrowserContext, Page } from "@playwright/test";

/** A portal's translated strings, read from its resx — so a spec asserts what the locale file says, not a copy of it. */
export function resx(app: "Admin" | "SupplierPortal", locale: string | null): Record<string, string> {
  const file = path.resolve(__dirname, "..", "..", app, "Resources", locale ? `SharedResource.${locale}.resx` : "SharedResource.resx");
  const xml = fs.readFileSync(file, "utf8");
  const out: Record<string, string> = {};
  for (const m of xml.matchAll(/<data name="([^"]+)"[^>]*>\s*<value>([\s\S]*?)<\/value>/g)) {
    out[m[1]] = m[2].replace(/&lt;/g, "<").replace(/&gt;/g, ">").replace(/&quot;/g, '"').replace(/&apos;/g, "'").replace(/&amp;/g, "&");
  }
  return out;
}

/** Switches a Blazor portal's UI language the way its /culture/set endpoint does: the ASP.NET Core culture cookie. */
export async function setPortalCulture(context: BrowserContext, baseUrl: string, culture: string): Promise<void> {
  await context.addCookies([{ name: ".AspNetCore.Culture", value: encodeURIComponent(`c=${culture}|uic=${culture}`), url: baseUrl }]);
}

/** Horizontal overflow of the page in CSS pixels (0 = nothing pushed past the viewport by longer translated text). */
export async function horizontalOverflow(page: Page): Promise<number> {
  return page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
}
