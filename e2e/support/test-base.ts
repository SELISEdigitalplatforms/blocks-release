import { test as base, expect } from "@playwright/test";
import { markReleaseTestFailed } from "./run-outcome";

// Shared `test` for the whole suite. Specs import from here instead of
// "@playwright/test" so the headed-mode pause applies everywhere.
//
// Headed runs hold the browser open for a moment after each test finishes, so
// the end state is actually watchable instead of vanishing the instant the
// assertions pass. Headless runs (CI, plain `npm test`) are untouched.
//
//   E2E_PAUSE_MS=0      disable
//   E2E_PAUSE_MS=30000  hold longer
//   E2E_PAUSE_MS=3000 npm test   force it on in headless too

function pauseMs(isHeaded: boolean): number {
  const configured = process.env.E2E_PAUSE_MS;

  if (configured !== undefined && configured !== "") {
    const parsed = Number(configured);
    return Number.isFinite(parsed) && parsed > 0 ? parsed : 0;
  }

  return isHeaded ? 10_000 : 0;
}

// Since 1381f89 (genesis-os 4.5.5 platform banners) a live banner with
// `details.autoOpen` opens a modal dialog once per browser, on the first signed-in
// page. Every test starts in a fresh browser context, so on dev the dialog covers
// whatever page a test opens and hides the rest of the page from the
// accessibility tree. The app remembers an opened dialog under
// `platform-banner:opened:<id>` = version in localStorage; mark the live banners
// as already opened (as for a returning user) before the app reads the answer.
// The banners themselves still render, and their data is passed through unchanged.
const PLATFORM_BANNERS_GET_ACTIVE = "**/api/os/PlatformBanners/GetActive**";
const PLATFORM_BANNER_OPENED_PREFIX = "platform-banner:opened:";

type ActiveBanner = { id?: unknown; version?: unknown; details?: { autoOpen?: unknown } | null };

export const test = base.extend<{ platformBannerDialogsSeen: void; pauseAfterEachTest: void }>({
  platformBannerDialogsSeen: [
    async ({ page }, use) => {
      await page.route(PLATFORM_BANNERS_GET_ACTIVE, async (route) => {
        // A banner poll can still be in flight when the test ends and the page closes;
        // then fetch rejects. Let such a request go unanswered instead of failing the worker.
        const response = await route.fetch().catch(() => null);
        if (!response) {
          await route.continue().catch(() => undefined);
          return;
        }
        const body = (await response.json().catch(() => null)) as { banners?: unknown } | null;
        const banners: ActiveBanner[] = Array.isArray(body?.banners) ? body.banners : [];
        const opened = banners
          .filter((banner) => banner?.details?.autoOpen && banner.id != null)
          .map((banner) => [
            `${PLATFORM_BANNER_OPENED_PREFIX}${String(banner.id)}`,
            String(banner.version),
          ]);
        if (opened.length > 0) {
          await page
            .evaluate((entries) => {
              for (const [key, value] of entries) window.localStorage.setItem(key, value);
            }, opened)
            .catch(() => undefined);
        }
        await route.fulfill({ response }).catch(() => undefined);
      });
      await use();
      await page.unrouteAll({ behavior: "ignoreErrors" });
    },
    { auto: true },
  ],
  pauseAfterEachTest: [
    async ({ page }, use, testInfo) => {
      const isHeaded = testInfo.project.use.headless === false;
      const ms = pauseMs(isHeaded);

      if (ms > 0) testInfo.setTimeout(testInfo.timeout + ms);

      await use();

      if (testInfo.project.name === "release") {
        if (testInfo.status !== "passed" && testInfo.status !== "skipped") {
          markReleaseTestFailed();
        }
      }

      if (ms > 0 && !page.isClosed()) {
        await page.waitForTimeout(ms);
      }
    },
    { auto: true },
  ],
});

export { expect };
export type { Page } from "@playwright/test";
