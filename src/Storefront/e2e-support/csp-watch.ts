import type { Page } from "@playwright/test";

/** One CSP violation the browser reported (a `securitypolicyviolation` event, or its console error). */
export type CspViolation = { source: "event" | "console"; directive: string; blocked: string; page: string };

/**
 * Collects every Content-Security-Policy violation on `page` for the rest of the test (ADR-0082): the DOM's
 * `securitypolicyviolation` events (registered before any page script runs, on every navigation and frame) AND the
 * console errors the browser logs for them ("Refused to …" / "Content Security Policy"), which also catch violations in
 * a frame or a worker. `consoleErrors` keeps every OTHER console error, for diagnostics only.
 */
export async function watchCsp(page: Page): Promise<{ violations: CspViolation[]; consoleErrors: string[] }> {
  const violations: CspViolation[] = [];
  const consoleErrors: string[] = [];
  await page.exposeBinding("__e2eCspViolation", (_source, v: Omit<CspViolation, "source">) => {
    violations.push({ source: "event", ...v });
  });
  await page.addInitScript(() => {
    document.addEventListener(
      "securitypolicyviolation",
      (e) => {
        const report = (window as unknown as { __e2eCspViolation?: (v: unknown) => void }).__e2eCspViolation;
        report?.({ directive: e.effectiveDirective, blocked: e.blockedURI, page: location.href });
      },
      true,
    );
  });
  page.on("console", (message) => {
    if (message.type() !== "error") return;
    const text = message.text();
    if (/Content Security Policy|Refused to (load|execute|apply|connect|frame|run|evaluate|create)/i.test(text)) {
      violations.push({ source: "console", directive: "", blocked: text.slice(0, 300), page: page.url() });
    } else {
      consoleErrors.push(text.slice(0, 300));
    }
  });
  return { violations, consoleErrors };
}

/** The `script-src` directive of a CSP header value. */
export function scriptSrc(csp: string): string {
  return /(?:^|;)\s*script-src ([^;]+)/.exec(csp)?.[1] ?? "";
}
