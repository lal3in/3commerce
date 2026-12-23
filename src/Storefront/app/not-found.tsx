import Link from "next/link";
import { getTranslations } from "next-intl/server";

// Themed, translated 404 for every notFound() and unmatched URL. Rendered inside the root layout, so it carries the
// storefront theme, header and footer (the default Next.js 404 is English and un-themed).
export default async function NotFound() {
  const t = await getTranslations("notFound");
  return (
    <section className="mx-auto max-w-xl py-16 text-center" data-testid="not-found">
      <p className="text-sm font-medium uppercase tracking-wide text-neutral-600">{t("code")}</p>
      <h1 className="mt-2 text-3xl font-bold">{t("title")}</h1>
      <p className="mt-3 text-neutral-700">{t("body")}</p>
      <div className="mt-6 flex justify-center gap-3">
        <Link href="/" className="rounded-md bg-neutral-900 px-4 py-2 text-sm font-medium text-white">
          {t("home")}
        </Link>
        <Link href="/search" className="rounded-md border border-neutral-300 px-4 py-2 text-sm font-medium">
          {t("shop")}
        </Link>
      </div>
    </section>
  );
}
