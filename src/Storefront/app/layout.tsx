import type { Metadata } from "next";
import Link from "next/link";
import { headers } from "next/headers";
import { NextIntlClientProvider } from "next-intl";
import { getLocale, getMessages, getTranslations } from "next-intl/server";
import "./globals.css";
import ConsentBanner from "@/components/consent/ConsentBanner";
import { LanguageSwitcher } from "@/components/i18n/LanguageSwitcher";
import { organizationJsonLd, siteUrl, webSiteJsonLd } from "@/lib/seo";
import { ThemeStyle } from "@/components/theme/ThemeStyle";
import { mergeTheme } from "@/lib/theme";
import { resolveStorefrontGate } from "@/lib/storefront-context";
import type { StorefrontGate } from "@/lib/gateway";
import { StorefrontPasswordGate } from "@/components/storefront/StorefrontPasswordGate";
import { FaroInit } from "@/components/telemetry/FaroInit";
import { resolveEnvironment } from "@/lib/telemetry/release";
import { safeJsonLd } from "@/lib/json-ld";
import type { AbstractMessages } from "@/i18n/locales";
import { clientMessagesFor } from "@/i18n/client-messages";

/** Browser RUM (lib/telemetry/faro.ts) is on unless FARO_ENABLED=false; runtime config, read per render. */
function rumConfig(): { enabled: boolean; traceOrigins: string[] } {
  return {
    enabled: (process.env.FARO_ENABLED ?? "true").toLowerCase() !== "false",
    // The browser-facing gateway origin, when it differs from the storefront's own (same-origin always propagates).
    traceOrigins: (process.env.PUBLIC_GATEWAY_URL ?? "")
      .split(",")
      .map((o) => o.trim())
      .filter(Boolean),
  };
}

// A store that is not open to everyone — a password store (shown or unlocked) or one opened by a preview link — must never
// be indexed (ADR-0083): only an Active, Public store is `indexable`. A gateway hiccup is treated as "not indexable".
async function storefrontGate(): Promise<StorefrontGate | null> {
  try {
    return await resolveStorefrontGate();
  } catch {
    return null;
  }
}

export async function generateMetadata(): Promise<Metadata> {
  const gate = await storefrontGate();
  const noindex = gate?.status === "password" || (gate?.status === "open" && !gate.config.indexable);
  return {
    metadataBase: new URL(siteUrl()),
    title: { default: "3commerce", template: "%s · 3commerce" },
    description: "A from-scratch e-commerce storefront.",
    ...(noindex ? { robots: { index: false, follow: false } } : {}),
  };
}

export default async function RootLayout({ children }: { children: React.ReactNode }) {
  // i18n_1: the request locale (session cookie → storefront defaultLanguage → Accept-Language → en,
  // see i18n/request.ts) drives every string below and the <html lang>. Messages are passed to the
  // client provider once here so client leaves (switcher, cart rows, forms) share one catalog.
  const [locale, messages, t, tcommon, headerList] = await Promise.all([
    getLocale(),
    getMessages(),
    getTranslations("header"),
    getTranslations("common"),
    headers(),
  ]);
  // Only the namespaces this route's client components use travel in the page payload (perf, E14).
  const clientMessages = clientMessagesFor(messages as AbstractMessages, headerList.get("x-pathname") ?? "/");
  const tf = await getTranslations("footer");
  const rum = rumConfig();
  // Per-storefront theme overrides (mt5_6): fetch the active storefront's sanitized tokens server-side and
  // merge them over the default. mergeTheme re-sanitizes as defence-in-depth. A gateway hiccup must never
  // 500 a page over a *look* — fall back to the default theme, exactly like the locale resolution does.
  // ADR-0083: a password-protected store shows ONLY its password page — every route — until it is unlocked.
  const gate = await storefrontGate();
  const theme = mergeTheme(gate?.status === "open" ? (gate.config.theme ?? null) : null);
  return (
    <html lang={locale}>
      <head>
        <ThemeStyle theme={theme} />
      </head>
      <body
        className="min-h-screen flex flex-col"
        style={{ background: "var(--color-bg)", color: "var(--color-text)", fontFamily: "var(--font-sans)" }}
      >
        <script
          type="application/ld+json"
          // Site-wide Organization JSON-LD (mt5_8). Emit one object per script for validators/extensions.
          dangerouslySetInnerHTML={{ __html: safeJsonLd(organizationJsonLd()) }}
        />
        <script
          type="application/ld+json"
          // Site-wide WebSite + SearchAction JSON-LD (mt5_8).
          dangerouslySetInnerHTML={{ __html: safeJsonLd(webSiteJsonLd()) }}
        />
        <NextIntlClientProvider locale={locale} messages={clientMessages}>
          <a
            href="#main-content"
            className="sr-only focus:not-sr-only focus:absolute focus:left-2 focus:top-2 focus:z-50 focus:rounded-md focus:bg-neutral-900 focus:px-4 focus:py-2 focus:text-sm focus:font-medium focus:text-white"
          >
            {tcommon("skipToContent")}
          </a>
          <header className="border-b border-neutral-200">
            <div className="mx-auto max-w-6xl px-4 h-16 flex items-center justify-between gap-6">
              <Link href="/" className="text-xl font-semibold tracking-tight" title={t("tips.home")}>
                {t("home")}
              </Link>
              <form action="/search" className="flex-1 max-w-md">
                <input
                  type="search"
                  name="q"
                  placeholder={t("searchPlaceholder")}
                  aria-label={t("searchLabel")}
                  title={t("tips.search")}
                  className="w-full rounded-md border border-neutral-300 px-3 py-2 text-sm focus:outline-none focus:ring-2 focus:ring-neutral-400"
                />
              </form>
              <nav className="flex items-center gap-4 text-sm">
                <Link href="/search" className="hover:underline" title={t("tips.shop")}>
                  {t("shop")}
                </Link>
                <Link href="/cart" className="hover:underline" title={t("tips.cart")}>
                  {t("cart")}
                </Link>
                <Link href="/account" className="hover:underline" title={t("tips.account")}>
                  {t("account")}
                </Link>
                <LanguageSwitcher />
              </nav>
            </div>
          </header>
          <main id="main-content" tabIndex={-1} className="focus:outline-none flex-1 mx-auto w-full max-w-6xl px-4 py-8">
            {gate?.status === "password" ? <StorefrontPasswordGate storefrontId={gate.storefrontId} name={gate.name} /> : children}
          </main>
          <footer className="border-t border-neutral-200 py-6 text-center text-sm text-neutral-500">
            {tf("tagline")}
          </footer>
          <ConsentBanner />
          {rum.enabled && <FaroInit environment={resolveEnvironment()} traceOrigins={rum.traceOrigins} />}
        </NextIntlClientProvider>
      </body>
    </html>
  );
}
