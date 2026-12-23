import type { AbstractMessages } from "./locales";
import config from "./client-namespaces.json";

/**
 * The slice of the catalog the browser needs: the `light` namespaces (browse pages, root layout) or `light` + `heavy`
 * (account, checkout, orders, privacy segment layouts). Server Components read the full catalog through next-intl on
 * the server; only client components need messages in the page payload. See i18n/client-namespaces.json and
 * scripts/check-messages.mjs.
 */
export function pickNamespaces(messages: AbstractMessages, set: "light" | "all"): AbstractMessages {
  const namespaces = set === "all" ? [...config.light, ...config.heavy] : config.light;
  const picked: AbstractMessages = {};
  for (const ns of namespaces) {
    if (messages[ns] !== undefined) picked[ns] = messages[ns];
  }
  return picked;
}
