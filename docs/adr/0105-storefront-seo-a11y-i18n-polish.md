# ADR-0105: Storefront SEO, accessibility, translation completeness and per-route messages

Status: Accepted (audit E14, quality "Storefront" findings)

## Context
The quality audit found: metadata and canonical only on the product page; a sitemap capped at 200 products with `lastModified = now`; Next's default un-themed English 404; no loading UI for cart/checkout/products; no skip link and nested `<main>` elements; `text-neutral-400` body text below WCAG AA; no reduced-motion rule; 26 keys missing from the non-English catalogs and no test to notice; a hard-coded "MM/YY" placeholder; and the whole 36 KB English catalog shipped to the browser on every page.

## Decision
- **SEO.** Home, `[storefront]` landing and search get `generateMetadata` with a canonical. Search is `noindex, follow` and canonicalises to `/search` (the query is not the page). A store that is not Active+Public (B4) stays `noindex` everywhere, unchanged.
- **Sitemap index.** `sitemap.ts` is replaced by route handlers: `/sitemap.xml` (an index), `/sitemap-pages.xml` (home, search) and `/sitemap-products/{n}` (1000 products each, paged from the public catalog listing in 100-product calls). `ProductHit` gains an additive `updatedAt` (the product row's `UpdatedAt`), which is the `<lastmod>`; the default listing order gains an `Id` tie-break so offset paging is stable. A non-crawlable store (private env, password, non-public) answers an empty index (B4). No new Catalog endpoint: the existing listing is already storefront-scoped and Active+Public-gated, which is exactly the sitemap's contract.
- **States.** `app/not-found.tsx` (themed, translated, inside the root layout) serves every `notFound()` and unmatched URL; `loading.tsx` skeletons for cart, checkout and search. **Products deliberately get none:** a `loading.tsx` above `products/[slug]` makes Next stream a 200 before `notFound()` runs, so a missing product would be a soft 404; a correct 404 status for crawlers wins, and the product fetch is ISR-cached (300 s) so the skeleton would rarely show.
- **Accessibility.** A skip link (first tab stop) targets `main#main-content`, the only `<main>` (privacy/preview now use `<div>`); a `prefers-reduced-motion` rule; readable `neutral-400` text becomes `neutral-600`, `green-600` text `green-700`.
- **Translations.** The missing keys are translated in de/es/fr/zh/yue; `scripts/check-messages.mjs` (part of `pnpm lint`, so of CI and e2e-verify A3zz25) fails when a locale lacks a key `en` has (or has a stray one). The card-expiry placeholder is a message.
- **Per-segment messages.** The root layout sends `NextIntlClientProvider` only the `light` namespaces (`i18n/client-namespaces.json`); the account, checkout, orders and privacy segment layouts nest an `AllMessagesProvider` that adds the `heavy` ones. Segment providers, not a per-URL pick in the root layout, because layouts persist across soft navigation (a per-URL pick sent the cart's slice to /checkout and rendered raw keys; caught by the cart-checkout spec). The same script fails the lint step when a `'use client'` file asks for a namespace in neither list. Server components keep the full catalog through next-intl's server config.

## Consequences
- Adding a namespace used by a client component means listing it in `client-namespaces.json` (lint tells you).
- axe-core was not added (new dependency, AGENTS.md); the Playwright spec pins the specific a11y fixes instead.
- The sitemap costs up to 10 catalog calls per 1000 products per crawl; responses are CDN-cacheable (`s-maxage=3600`).
