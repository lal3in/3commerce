import type { AbstractMessages } from "./locales";
import config from "./client-namespaces.json";

/**
 * The slice of the catalog the browser needs for `pathname`. Server Components read the full catalog through
 * next-intl on the server; only client components need messages in the page payload, and browse pages (home,
 * search, product, cart, login) need a fraction of it. See i18n/client-namespaces.json + scripts/check-messages.mjs.
 */
export function clientMessagesFor(messages: AbstractMessages, pathname: string): AbstractMessages {
  const first = pathname.split("/").filter(Boolean)[0]?.toLowerCase() ?? "";
  const namespaces = config.heavyRoutes.includes(first) ? [...config.light, ...config.heavy] : config.light;
  const picked: AbstractMessages = {};
  for (const ns of namespaces) {
    if (messages[ns] !== undefined) picked[ns] = messages[ns];
  }
  return picked;
}
