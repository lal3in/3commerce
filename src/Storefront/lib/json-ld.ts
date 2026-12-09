// Structured-data serialisation (audit F-K). `JSON.stringify` does not escape `<`, so a product title such as
// `</script><script>…` placed inside <script type="application/ld+json"> would close the tag and run. Catalog data
// comes from admins AND third-party importers, so every JSON-LD script goes through this one helper.

const ESCAPES: Record<string, string> = {
  "<": "\\u003c",
  ">": "\\u003e",
  "&": "\\u0026",
  "\u2028": "\\u2028",
  "\u2029": "\\u2029",
};

/** JSON text that is safe to embed in an inline <script>: `< > &` and U+2028/2029 become \uXXXX (same data when parsed). */
export function safeJsonLd(value: unknown): string {
  return JSON.stringify(value).replace(/[<>&\u2028\u2029]/g, (c) => ESCAPES[c]);
}
