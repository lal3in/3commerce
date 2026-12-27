/**
 * The storefront's browser security policy (audit B3 / F-G, ADR-0082). ONE place: next.config.ts sends the static
 * headers on every response, proxy.ts (Next middleware) sends the per-request nonce CSP on every page.
 *
 * Adding a third-party browser dependency (a script, a frame, an API the browser calls, a font host) means adding
 * its origin to the matching directive below AND to ADR-0082's table — otherwise the CSP blocks it and the
 * `security-headers` Playwright spec (no `securitypolicyviolation` on the key pages) goes red.
 */

/**
 * Stripe Payment Element (SAQ-A, card data never touches us) — Stripe's documented CSP allowances: Stripe.js and its
 * frames (incl. 3-D Secure via hooks.stripe.com) and the API it calls. The storefront has no Stripe.js yet (payment is
 * confirmed server-side / by the mock provider), so these are forward-looking — but kept, so wiring the Payment
 * Element in never has to rediscover them.
 */
export const STRIPE_SCRIPT_SOURCES = ["https://js.stripe.com", "https://*.js.stripe.com"] as const;
export const STRIPE_FRAME_SOURCES = ["https://js.stripe.com", "https://*.js.stripe.com", "https://hooks.stripe.com"] as const;
export const STRIPE_CONNECT_SOURCES = ["https://api.stripe.com"] as const;

export type CspOptions = {
  nonce: string;
  /** `next dev` needs eval for React Refresh and a websocket for HMR; a production build needs neither. */
  dev: boolean;
  /** The request arrived over https (TLS terminated upstream): also upgrade any stray http sub-resource. */
  https: boolean;
  /** Extra origins the browser may call — the browser-facing gateway (PUBLIC_GATEWAY_URL) when it differs from ours. */
  connectOrigins?: readonly string[];
};

/**
 * Nonce-based CSP for a page. Next.js reads the nonce back from the request's Content-Security-Policy header and puts
 * it on its own bootstrap + flight scripts; 'strict-dynamic' then trusts the chunks those load, so no host list (and
 * never 'unsafe-inline') is needed for scripts. `<script type="application/ld+json">` blocks are data, not script —
 * CSP does not apply to them (their escaping is ADR/audit F-K's job). Styles keep 'unsafe-inline': React `style=`
 * attributes, the per-storefront theme `<style>` (sanitised tokens, mt5_6) and Stripe's injected styles.
 */
export function buildCsp({ nonce, dev, https, connectOrigins = [] }: CspOptions): string {
  const directives: Array<[string, string[]]> = [
    ["default-src", ["'self'"]],
    // 'self' + https: hosts only matter to a CSP2-era browser that ignores 'strict-dynamic'.
    ["script-src", ["'self'", `'nonce-${nonce}'`, "'strict-dynamic'", ...STRIPE_SCRIPT_SOURCES, ...(dev ? ["'unsafe-eval'"] : [])]],
    ["style-src", ["'self'", "'unsafe-inline'"]],
    // Product imagery comes from any https host (catalog importers); SafeImage degrades unknown hosts to a plain <img>.
    ["img-src", ["'self'", "data:", "blob:", "https:"]],
    ["font-src", ["'self'", "data:"]],
    // Same-origin covers the API routes, server actions and the Faro relay (/rum, ADR-0066) — RUM never leaves the
    // origin, and GlitchTip is fed server-side by that relay (ADR-0067), so neither needs a host here.
    ["connect-src", ["'self'", ...STRIPE_CONNECT_SOURCES, ...connectOrigins, ...(dev ? ["ws:", "wss:"] : [])]],
    ["frame-src", [...STRIPE_FRAME_SOURCES]],
    ["worker-src", ["'self'", "blob:"]],
    ["manifest-src", ["'self'"]],
    ["object-src", ["'none'"]],
    ["base-uri", ["'self'"]],
    ["form-action", ["'self'"]],
    // Nothing frames the storefront (admin preview opens a tab; Stripe frames are children, not ancestors).
    ["frame-ancestors", ["'none'"]],
  ];
  const policy = directives.map(([name, values]) => `${name} ${values.join(" ")}`);
  if (https) policy.push("upgrade-insecure-requests");
  return policy.join("; ");
}

/** Browser-facing gateway origins (PUBLIC_GATEWAY_URL, comma-separated) — same parsing as the Faro trace origins. */
export function publicGatewayOrigins(): string[] {
  return (process.env.PUBLIC_GATEWAY_URL ?? "")
    .split(",")
    .map((o) => o.trim())
    .filter(Boolean)
    .flatMap((o) => {
      try {
        return [new URL(o).origin];
      } catch {
        return [];
      }
    });
}

/** HSTS value: a year, subdomains included, NO preload (preload is an owner opt-in — it is hard to undo). */
export const HSTS_VALUE = "max-age=31536000; includeSubDomains";

/**
 * Headers every storefront response carries (pages, API routes, static files). X-Frame-Options backs up
 * `frame-ancestors` for old browsers; Permissions-Policy switches off powerful features we never use and keeps the
 * Payment Request API for us + Stripe's frame (Apple Pay / Google Pay in the Payment Element).
 */
export const STATIC_SECURITY_HEADERS: ReadonlyArray<{ key: string; value: string }> = [
  { key: "X-Content-Type-Options", value: "nosniff" },
  { key: "Referrer-Policy", value: "strict-origin-when-cross-origin" },
  { key: "X-Frame-Options", value: "DENY" },
  { key: "Permissions-Policy", value: 'camera=(), microphone=(), geolocation=(), usb=(), payment=(self "https://js.stripe.com")' },
];

/** True when the request reached our edge over https — the first X-Forwarded-Proto hop, else the URL's own scheme. */
export function arrivedOverHttps(forwardedProto: string | null, urlProtocol: string): boolean {
  const first = forwardedProto?.split(",")[0]?.trim().toLowerCase();
  return first ? first === "https" : urlProtocol === "https:";
}
