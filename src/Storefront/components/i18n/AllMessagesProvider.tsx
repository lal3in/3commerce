import { NextIntlClientProvider } from "next-intl";
import { getLocale, getMessages } from "next-intl/server";
import { pickNamespaces } from "@/i18n/client-messages";
import type { AbstractMessages } from "@/i18n/locales";

/**
 * Segment-level provider for the routes whose client components need the heavy namespaces (account, checkout, orders,
 * privacy). The root layout sends only the light slice; this nested provider replaces it for its subtree, so it is
 * correct on soft navigation as well (layouts persist, URLs do not).
 */
export async function AllMessagesProvider({ children }: { children: React.ReactNode }) {
  const [locale, messages] = await Promise.all([getLocale(), getMessages()]);
  return (
    <NextIntlClientProvider locale={locale} messages={pickNamespaces(messages as AbstractMessages, "all")}>
      {children}
    </NextIntlClientProvider>
  );
}
