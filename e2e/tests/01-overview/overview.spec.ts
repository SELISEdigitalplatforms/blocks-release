import { test, expect } from "../../support/test-base";
import { sidebarNavItem } from "../../support/auth-helpers";
import { e2eCredentials } from "../../support/env";
import { openReleaseConsole, openReleaseOverview } from "../../support/release-helpers";

/**
 * Console + Project Overview ("Project Details" / "Core APIs") as a single
 * end-to-end pass through the console → project → deployment nav.
 *
 * One top-level `test` is used (rather than separate tests per section) so the
 * whole file can be invoked as a single test invocation.
 *
 * Uses the shared project from suite.setup.spec.ts (one login per suite).
 * Does not log out: later suite tests reuse this same authenticated session.
 */
test.describe("Console & Project Overview", () => {
  test("Console, Project Overview, and Deployment nav", async ({ page }) => {
    // -------------------------------------------------------------------------
    // Section 1: Console topbar (theme / language / notifications / app switcher /
    // user menu)
    // -------------------------------------------------------------------------
    await openReleaseConsole(page);
    // The topbar theme switcher is a "Change theme" dropdown of Auto/Light/Dark radio items.
    const themeButton = page.getByRole("button", { name: "Change theme" });
    const autoItem = page.getByRole("menuitemradio", { name: "Auto" });
    const lightItem = page.getByRole("menuitemradio", { name: "Light" });
    const darkItem = page.getByRole("menuitemradio", { name: "Dark" });
    const checkedItem = page.locator('[role="menuitemradio"][aria-checked="true"]');

    await test.step("[Positive] theme switcher offers Auto/Light/Dark and has an active theme", async () => {
      await expect(themeButton).toBeVisible({ timeout: 30_000 });
      await themeButton.click();
      await expect(autoItem).toBeVisible({ timeout: 30_000 });
      await expect(lightItem).toBeVisible();
      await expect(darkItem).toBeVisible();
      await expect(checkedItem).toHaveCount(1);
      await page.keyboard.press("Escape");
    });

    await test.step("[Positive] switching to Dark applies the dark theme", async () => {
      await themeButton.click();
      await darkItem.click();
      await expect(page.locator("html")).toHaveClass(/dark/);
      await themeButton.click();
      await expect(darkItem).toHaveAttribute("aria-checked", "true");
      await lightItem.click();
      await expect(page.locator("html")).not.toHaveClass(/dark/);
    });

    // Since genesis-os 4.5.0 (18b48be) the switcher is a "Change language" button showing the
    // current code, opening a menu of radio items; since #260 the menu lists every enabled
    // language, not only English.
    await test.step("[Positive] language selector shows EN and lists English with the enabled languages", async () => {
      const languageButton = page.getByRole("button", { name: "Change language" });
      await expect(languageButton).toBeVisible();
      await expect(languageButton).toHaveText(/^en$/i);
      await languageButton.click();
      const languageMenu = page.getByRole("menu", { name: "Change language" });
      await expect(languageMenu).toBeVisible();
      await expect(languageMenu.getByRole("menuitemradio", { name: "English" })).toBeVisible();
      expect(await languageMenu.getByRole("menuitemradio").count()).toBeGreaterThan(1);
      await page.keyboard.press("Escape");
    });

    await test.step("[Negative] only the current language (English) is checked", async () => {
      const languageButton = page.getByRole("button", { name: "Change language" });
      await languageButton.click();
      const languageMenu = page.getByRole("menu", { name: "Change language" });
      await expect(languageMenu.getByRole("menuitemradio", { checked: true })).toHaveCount(1);
      await expect(languageMenu.getByRole("menuitemradio", { name: "English" })).toHaveAttribute(
        "aria-checked",
        "true",
      );
      await page.keyboard.press("Escape");
    });

    await test.step("[Positive] notification bell opens the notifications popover (M8)", async () => {
      await page.getByTestId("notification-bell").click();
      await expect(page.getByText("Notifications", { exact: true })).toBeVisible();
      await expect(page.getByRole("button", { name: "Mark all as read" })).toBeVisible();

      // Scope the row lookup to the popover area: the "Notifications" heading
      // is in the popover header, and rows are clickable divs rendered after
      // it. The Radix popover's accessible name comes from the trigger button
      // (not from the "Notifications" text), so use a text-based root instead
      // of getByRole("dialog", { name: "Notifications" }).
      const popoverRoot = page
        .locator("div")
        .filter({ has: page.getByText("Notifications", { exact: true }) })
        .filter({ has: page.getByRole("button", { name: "Mark all as read" }) })
        .last();
      const firstRow = popoverRoot
        .locator('div[class*="cursor-pointer"]')
        .filter({ has: page.getByText(/./) })
        .first();
      if (await firstRow.isVisible({ timeout: 1_000 }).catch(() => false)) {
        await firstRow.click();
        // Re-open the popover if the click navigated away.
        const stillOpen = await page
          .getByRole("button", { name: "Mark all as read" })
          .isVisible()
          .catch(() => false);
        if (!stillOpen) {
          await page.getByTestId("notification-bell").click();
        }
        await page.getByRole("button", { name: "Mark all as read" }).click();
      }
      await page.keyboard.press("Escape");
    });

    await test.step("[Positive] app switcher (grid icon) opens the SELISE Blocks apps list (M9)", async () => {
      const appSwitcher = page.getByRole("button", { name: "SELISE Blocks apps" });
      await expect(appSwitcher).toBeVisible({ timeout: 10_000 });
      await appSwitcher.click();
      await expect(page.getByText("SELISE Blocks", { exact: true })).toBeVisible();

      // Confirm the popover lists at least one app entry. We don't pin
      // specific app names because the list is rendered from a
      // tenant-supplied catalog and varies by environment.
      const popoverLinks = page.locator("a, button").filter({
        has: page.getByText(/Release|OS|IAM|Studio|Monitor|Logic|Data|Utilities|Agents/i),
      });
      await expect(popoverLinks.first()).toBeVisible({ timeout: 10_000 });

      await page.keyboard.press("Escape");
    });

    await test.step("[Security] user menu exposes account info and a Log out action (not clicked) (M5+M6)", async () => {
      const userMenuButton = page.getByRole("button", { name: "Open user menu" });
      await expect(userMenuButton).toBeVisible({ timeout: 10_000 });
      await userMenuButton.click();
      const userMenu = page.getByRole("menu", { name: "Open user menu" });
      await expect(userMenu).toBeVisible();
      await expect(userMenu.getByText("Log out", { exact: true })).toBeVisible();
      await expect(userMenu.getByRole("menuitem", { name: "My Profile" })).toBeVisible();

      // Account metadata rendered as plain text under the initials avatar.
      // Email is asserted against the configured credential (not hardcoded);
      // the role and display name are checked for presence and non-emptiness
      // because the backend's values are tenant-specific.
      const { email } = e2eCredentials();
      await expect(userMenu.getByText(email, { exact: true })).toBeVisible();
      const userNameLine = userMenu.locator("p").filter({ hasText: "User name:" });
      await expect(userNameLine).toBeVisible();
      const displayName = (await userNameLine.innerText()).replace(/^User name:\s*/i, "").trim();
      expect(displayName.length).toBeGreaterThan(0);
      const roleLine = userMenu.locator("p").nth(2);
      const role = (await roleLine.innerText()).trim();
      expect(role.length).toBeGreaterThan(0);

      await page.keyboard.press("Escape");
    });

    // -------------------------------------------------------------------------
    // Section 2: Console project list (sections rendered below the project
    // cards).
    // -------------------------------------------------------------------------
    await test.step("[Positive] Your Blocks Projects section lists at least one project", async () => {
      await expect(page.getByRole("heading", { name: "Your Blocks Projects" })).toBeVisible();
      await expect(page.getByText("Add Project", { exact: true })).toBeVisible();
    });

    await test.step("[Positive] Resources section (Read Docs/Install CLI/Bootstrap) is visible", async () => {
      await expect(page.getByText("Resources", { exact: true })).toBeVisible();
      await expect(page.getByRole("heading", { name: "Read Docs", exact: true })).toBeVisible();
      await expect(page.getByRole("heading", { name: "Install CLI", exact: true })).toBeVisible();
      await expect(page.getByRole("heading", { name: "Bootstrap", exact: true })).toBeVisible();
    });

    // -------------------------------------------------------------------------
    // Section 3: Project Overview → Project Details → Core APIs.
    // -------------------------------------------------------------------------
    await openReleaseOverview(page);

    await test.step("[Positive] Project Details card shows core metadata fields", async () => {
      await expect(page.getByRole("heading", { name: "Project Details" })).toBeVisible();
      await expect(
        page.getByText("Core configuration and metadata for this project"),
      ).toBeVisible();
      await expect(page.getByText("Name", { exact: true })).toBeVisible();
      await expect(page.getByText("X-Blocks-Key", { exact: true })).toBeVisible();
      await expect(page.getByRole("main").getByText("Environment", { exact: true })).toBeVisible();
      await expect(page.getByText("Last updated Date", { exact: true })).toBeVisible();
      await expect(page.getByText("Created Date", { exact: true })).toBeVisible();
    });

    await test.step("[Security] the X-Blocks-Key value is masked, not shown in full", async () => {
      const keyRow = page.getByText("X-Blocks-Key", { exact: true }).locator("..");
      await expect(keyRow).toContainText("*");
    });

    await test.step("[Positive] X-Blocks-Key value can be copied to clipboard", async () => {
      const keyRow = page.getByText("X-Blocks-Key", { exact: true }).locator("..");
      const copyButton = keyRow.getByRole("button");

      await expect(copyButton).toBeVisible();
      await page.context().grantPermissions(["clipboard-read", "clipboard-write"]);
      await copyButton.click();

      await expect(async () => {
        const clipboardText = await page.evaluate(async () => navigator.clipboard.readText());
        expect(clipboardText.trim().length).toBeGreaterThan(0);
      }).toPass({ timeout: 10_000 });
    });

    await test.step("[Positive] Core APIs section lists endpoint groups with counts", async () => {
      await expect(page.getByRole("heading", { name: "Core APIs" })).toBeVisible();
      await expect(page.getByText("Available endpoints for this module")).toBeVisible();
      await expect(page.getByText(/^\d+ Endpoints$/)).toBeVisible();
      await expect(page.getByText("Auth", { exact: true })).toBeVisible();
      await expect(page.getByRole("button", { name: "Build" })).toHaveAttribute(
        "aria-expanded",
        "false",
      );
    });

    await test.step("[Positive] Core APIs group can be expanded and a per-endpoint copy works (M10)", async () => {
      const buildGroup = page.getByRole("button", { name: "Build" });
      await expect(buildGroup).toHaveAttribute("aria-expanded", "false");

      // Expand and assert the endpoint list is reachable.
      await buildGroup.click();
      await expect(buildGroup).toHaveAttribute("aria-expanded", "true");
      // The first endpoint is the bare "/api/Build" call. Assert its URL fragment
      // is rendered to confirm the group body is visible.
      const buildEndpointText = page.getByText("/api/Build").first();
      await expect(buildEndpointText).toBeVisible({ timeout: 5_000 });

      // Scope the per-endpoint Copy button to the Build row. The whole
      // Core APIs section has many Copy buttons (X-Blocks-Key, every endpoint
      // in every group) — we want the one that sits next to the "Build /api/Build"
      // entry. Walk up from the URL text to find its sibling Copy button.
      await page.context().grantPermissions(["clipboard-read", "clipboard-write"]);
      const buildRow = buildEndpointText.locator(
        'xpath=ancestor::*[.//*[@aria-label="Copy" or normalize-space(text())="Copy as cURL"]][1]',
      );
      const buildCopy = buildRow.getByRole("button", { name: "Copy" }).first();
      await buildCopy.scrollIntoViewIfNeeded();
      await buildCopy.click();
      await expect(async () => {
        const text = await page.evaluate(async () => navigator.clipboard.readText());
        expect(text.trim().length).toBeGreaterThan(0);
      }).toPass({ timeout: 5_000 });

      // Collapse again to leave the section in its original state.
      await buildGroup.click();
      await expect(buildGroup).toHaveAttribute("aria-expanded", "false");
    });

    await test.step("[Positive] sidebar shows PROJECT and ENVIRONMENT context", async () => {
      await expect(page.getByText(/^Project$/i)).toBeVisible();
      await expect(page.getByRole("button", { name: /Environment/i })).toBeVisible();
    });

    // -------------------------------------------------------------------------
    // Section 4: Deployment nav from Project Overview.
    // -------------------------------------------------------------------------
    await test.step("[Positive] Deployment nav item switches to the Deployment section", async () => {
      await sidebarNavItem(page, "Deployment").click();
      await expect(page.getByRole("heading", { name: "Deployment Overview" })).toBeVisible();
    });

    await test.step("[Positive] Back to console returns to the project list", async () => {
      await page.getByRole("button", { name: "Back to console" }).click();
      // Leaving the project ends the impersonation first; the guard shows
      // "Returning to the console…" until that call returns. Wait for the guard
      // to finish, then for the console list, within the suite's 30 s console bound.
      await expect(page.getByText("Returning to the console…")).toBeHidden({ timeout: 30_000 });
      await expect(page.getByRole("heading", { name: "Your Blocks Projects" })).toBeVisible({
        timeout: 30_000,
      });
    });
  });
});
