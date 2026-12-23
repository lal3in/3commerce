import type { Page } from "@playwright/test";

// Condition-based "the page has settled" waits (audit E15): they replace fixed `waitForTimeout` sleeps, which are
// either too short on a loaded runner (flaky) or wasted time on a fast one.

const SETTLE_TIMEOUT_MS = 15_000;

/**
 * Resolves once every <img> on the page finished loading or failing AND the image set held still across two polls
 * 250 ms apart. The second condition is what a fixed sleep stood in for: an image that fails fires onError, the
 * component (SafeImage / the admin placeholder) swaps in a fallback src, and that fallback must decode too — so a
 * single "all complete" check can pass in the instant between the failure and the swap.
 * With `scroll`, lazy images are requested first (forced eager, plus a scroll to the bottom and back).
 * Never throws: on timeout the caller's own assertion reports what is still broken.
 */
export async function imagesSettled(page: Page, options: { scroll?: boolean } = {}): Promise<void> {
  if (options.scroll) {
    await page.evaluate(async () => {
      document.querySelectorAll<HTMLImageElement>('img[loading="lazy"]').forEach((i) => (i.loading = "eager"));
      const frame = () => new Promise<void>((r) => requestAnimationFrame(() => requestAnimationFrame(() => r())));
      window.scrollTo(0, document.body.scrollHeight);
      await frame();
      window.scrollTo(0, 0);
      await frame();
    });
  }

  await page
    .waitForFunction(
      () => {
        const images = Array.from(document.images);
        const signature = images.map((i) => `${i.currentSrc || i.src}|${i.complete}`).join("\n");
        const w = window as unknown as { __e2eImageSignature?: string };
        const unchanged = w.__e2eImageSignature === signature;
        w.__e2eImageSignature = signature;
        return unchanged && images.every((i) => i.complete);
      },
      undefined,
      { timeout: SETTLE_TIMEOUT_MS, polling: 250 },
    )
    .catch(() => undefined);
}

/** Web fonts loaded and images settled: what a screenshot needs to look the same run to run. */
export async function visuallySettled(page: Page): Promise<void> {
  await page.evaluate(() => document.fonts.ready.then(() => undefined));
  await imagesSettled(page);
}
