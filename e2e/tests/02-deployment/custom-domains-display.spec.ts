import { test, expect, type Page } from "../../support/test-base";
import type { Locator, Route, TestInfo } from "@playwright/test";
import { openReleaseDeployment } from "../../support/release-helpers";
import { readReleaseProject } from "../../support/release-project";

/**
 * Several custom domains per repository are shown on every Release view (#304, spec §10).
 *
 * No real domain can be verified from the runner and the Release client has no domain
 * editor, so the display is tested with `page.route` stubs at the blocks-release API
 * boundary (the webhook-mode-responses.spec.ts pattern, author decision A9): repos-list
 * serves three fake repositories (several domains, an older single-domain record, and a
 * custom-domains-only one), repo-details and the build details call serve `e2e/multi` with
 * one build carrying the same list, and build/settings serves one provider so the
 * Settings modal can open. No server state changes, so there is nothing to clean up.
 *
 * Saving, checking, deploying and archiving domains are proven by the server's xUnit and
 * integration tests (spec §12).
 */

const MULTI_REPO_ID = "e2e-custom-domains-multi";
const LEGACY_REPO_ID = "e2e-custom-domains-legacy";
const ONLY_REPO_ID = "e2e-custom-domains-only";
const MULTI_BUILD_ID = "e2e-custom-domains-build";
const MULTI_BUILD_EVENT = "push";

const MULTI_DOMAINS = [
  "https://a.e2e.example.com",
  "https://b.e2e.example.com",
  "https://c.e2e.example.com",
];
const LEGACY_DOMAIN = "https://legacy.e2e.example.com";
const ONLY_DOMAIN = "https://only.e2e.example.com";

const LABEL_TEXT = "Custom Deployment URLs";
const NOT_DEPLOYED_TEXT = "Not deployed: custom domains only";
const DOMAIN_BOTH_TEXT = "Default and custom domains";
const DOMAIN_CUSTOM_TEXT = "Custom domains only";

const DESKTOP = { width: 1440, height: 900 };
const MOBILE = { width: 390, height: 844 };

function okEnvelope<T>(data: T) {
  return {
    isSuccess: true,
    statusCode: 200,
    message: null,
    errors: null,
    data,
  };
}

const fulfillJson = (route: Route, status: number, body: unknown) =>
  route.fulfill({
    status,
    contentType: "application/json",
    body: JSON.stringify(body),
  });

type DomainFields = {
  customDeploymentUrl: string | null;
  customDeploymentUrls?: string[];
  isCustomDomainOnly?: boolean;
};

function fakeRepo(itemId: string, repoName: string, domains: DomainFields) {
  const shortName = repoName.split("/").pop();
  return {
    sourceRepoId: `src-${itemId}`,
    sourceReference: null,
    blocksUserId: null,
    projectId: null,
    projectName: null,
    itemId,
    repoName,
    branch: "main",
    repoUrl: `https://github.com/${repoName}`,
    defaultDeploymentUrl: `https://${shortName}-default.e2e.example.test`,
    ...domains,
    deploymentType: "Manual",
    commit: null,
    lastDeploymentDate: null,
    deployedNamespace: null,
    lastDeploymentStatus: null,
    deploySettings: {},
    createdDate: "2026-12-01T00:00:00Z",
    lastUpdatedDate: "2026-12-01T00:00:00Z",
    createdBy: null,
    language: null,
    lastUpdatedBy: null,
    organizationIds: [],
    tags: [],
  };
}

const multiRepo = fakeRepo(MULTI_REPO_ID, "e2e/multi", {
  customDeploymentUrls: MULTI_DOMAINS,
  customDeploymentUrl: MULTI_DOMAINS[0],
});
// An older record: no list, only the single field.
const legacyRepo = fakeRepo(LEGACY_REPO_ID, "e2e/legacy", {
  customDeploymentUrl: LEGACY_DOMAIN,
});
const onlyRepo = fakeRepo(ONLY_REPO_ID, "e2e/only", {
  customDeploymentUrls: [ONLY_DOMAIN],
  customDeploymentUrl: ONLY_DOMAIN,
  isCustomDomainOnly: true,
});

const multiBuild = {
  blocksUserId: "u1",
  repoId: MULTI_REPO_ID,
  repoName: multiRepo.repoName,
  repoUrl: multiRepo.repoUrl,
  defaultDeploymentUrl: multiRepo.defaultDeploymentUrl,
  customDeploymentUrl: MULTI_DOMAINS[0],
  customDeploymentUrls: MULTI_DOMAINS,
  isCustomDomainOnly: false,
  commit: "abc123",
  branch: "main",
  imageName: "img",
  status: "Succeeded",
  eventName: MULTI_BUILD_EVENT,
  duration: 12,
  buildImageName: null,
  pipelineRunName: "pr-custom-domains-1",
  html_url: null,
  events: [],
  itemId: MULTI_BUILD_ID,
  createdDate: "2026-12-01T00:00:00Z",
  lastUpdatedDate: "2026-12-01T00:00:00Z",
  createdBy: "e2e",
  language: null,
  lastUpdatedBy: null,
  organizationIds: [],
  tags: [],
};

const azureSpecs = [
  {
    id: "provider-azure",
    name: "Azure",
    region: [
      {
        id: "region-west-europe",
        name: "West Europe",
        machineSpecs: [{ id: "spec-active", name: "Standard", status: "active" }],
      },
    ],
  },
];

async function installCustomDomainStubs(page: Page) {
  await page.route("**/build/repos-list**", async (route) => {
    if (route.request().method() !== "GET") return route.fallback();
    await fulfillJson(route, 200, okEnvelope([multiRepo, legacyRepo, onlyRepo]));
  });

  await page.route("**/build/repo-details**", async (route) => {
    if (route.request().method() !== "GET") return route.fallback();
    const repoId = new URL(route.request().url()).searchParams.get("RepoId");
    if (repoId !== MULTI_REPO_ID) return route.fallback();
    await fulfillJson(
      route,
      200,
      okEnvelope({ repo: multiRepo, build: [multiBuild], totalCount: 1 }),
    );
  });

  await page.route("**/build/settings**", async (route) => {
    if (route.request().method() !== "GET") return route.fallback();
    await fulfillJson(route, 200, okEnvelope(azureSpecs));
  });

  // The deployment details page reads one build: GET /build?buildId=<id>.
  await page.route("**/build?**", async (route) => {
    const url = route.request().url();
    if (route.request().method() !== "GET" || !url.includes(`buildId=${MULTI_BUILD_ID}`)) {
      return route.fallback();
    }
    if (url.includes("/reports")) return route.fallback();
    await fulfillJson(route, 200, okEnvelope(multiBuild));
  });
}

/** The shared project's id, or skip: every route below is scoped to it. */
function projectItemId(): string {
  const itemId = readReleaseProject()?.itemId;
  test.skip(!itemId, "No shared Release project fixture");
  return itemId ?? "";
}

/** Installs the stubs and opens the Deployment home, which then lists the three fake repositories. */
async function openStubbedHome(page: Page) {
  await installCustomDomainStubs(page);
  // The shared navigation helper uses the desktop sidebar (behind a menu button on mobile),
  // so reach the project at desktop width and switch to the test's own viewport afterwards.
  const viewport = page.viewportSize();
  await page.setViewportSize(DESKTOP);
  await openReleaseDeployment(page);
  if (viewport) await page.setViewportSize(viewport);
  await expect(repoCard(page, "multi")).toBeVisible({ timeout: 30_000 });
}

/** Opens `e2e/multi`'s repository page directly (a card click first checks GitHub access). */
async function openMultiRepoPage(page: Page) {
  const itemId = projectItemId();
  const target = new URL(page.url());
  target.pathname = `/app/${itemId}/deployment/repo/${MULTI_REPO_ID}`;
  target.search = "";
  await page.goto(target.toString(), { waitUntil: "domcontentloaded" });
  await expect(page.getByRole("heading", { name: "Deployment Information" })).toBeVisible({
    timeout: 30_000,
  });
}

/** The repository card whose header reads "Deploys for <shortName>". */
function repoCard(page: Page, shortName: string): Locator {
  return page
    .getByRole("button")
    .filter({ has: page.getByText(`Deploys for ${shortName}`, { exact: true }) });
}

function customDomainLinks(scope: Locator | Page): Locator {
  return scope.getByTestId("custom-domain-list").getByRole("link");
}

/** Every domain is its own link, in list order, with the domain as its target and its name. */
async function expectDomainLinks(scope: Locator | Page, domains: string[]) {
  const links = customDomainLinks(scope);
  await expect(links).toHaveText(domains);
  for (const [index, domain] of domains.entries()) {
    await expect(links.nth(index)).toHaveAttribute("href", domain);
    await expect(links.nth(index)).toBeVisible();
  }
}

async function expectNoHorizontalScroll(page: Page) {
  const overflow = await page.evaluate(
    () => document.documentElement.scrollWidth - window.innerWidth,
  );
  expect(overflow, "page scrolls horizontally").toBeLessThanOrEqual(0);
}

async function setTheme(page: Page, theme: "light" | "dark") {
  await page.emulateMedia({ colorScheme: theme });
  await page.evaluate((t) => {
    document.documentElement.classList.remove("light", "dark");
    document.documentElement.classList.add(t);
  }, theme);
  await expect(page.locator("html")).toHaveClass(new RegExp(`\\b${theme}\\b`));
}

/** Light and dark screenshots for the spec's §4 visual check. */
async function captureThemes(page: Page, testInfo: TestInfo, name: string) {
  for (const theme of ["light", "dark"] as const) {
    await setTheme(page, theme);
    const path = testInfo.outputPath(`${name}-${theme}.png`);
    await page.screenshot({ path, fullPage: true });
    await testInfo.attach(`${name}-${theme}`, { path, contentType: "image/png" });
  }
  await setTheme(page, "light");
}

async function stepHomeCards(page: Page) {
  await openStubbedHome(page);

  const multi = repoCard(page, "multi");
  // H14, S3: the plural label and one link per domain, in list order, primary first.
  await expect(multi.getByText(LABEL_TEXT, { exact: true })).toBeVisible();
  await expectDomainLinks(multi, MULTI_DOMAINS);

  // H15, S4: an older record with no list shows its single domain.
  await expectDomainLinks(repoCard(page, "legacy"), [LEGACY_DOMAIN]);
}

async function stepMultiRepoPage(page: Page) {
  await openMultiRepoPage(page);
  // H14, S3: the repository page lists the same three links in order.
  await expect(page.getByText(LABEL_TEXT, { exact: true })).toBeVisible();
  await expectDomainLinks(page, MULTI_DOMAINS);
}

test.describe("Several custom domains per repository (#304), desktop", () => {
  test.use({ viewport: DESKTOP });

  test("[Positive] 1. Repository cards list every custom domain in order (H14, H15, S3, S4)", async ({
    page,
  }, testInfo) => {
    test.setTimeout(180_000);
    projectItemId();
    await stepHomeCards(page);
    await captureThemes(page, testInfo, "step1-home-1440x900");
  });

  test("[Positive] 2. A custom-domains-only card shows the plural note and its domain (S5)", async ({
    page,
  }) => {
    test.setTimeout(180_000);
    projectItemId();
    await openStubbedHome(page);

    const only = repoCard(page, "only");
    // S5: "Deploys to" shows the default domain as not deployed, with the plural text.
    await expect(only.getByTestId("custom-domain-only-target")).toContainText(NOT_DEPLOYED_TEXT);
    // S5: the custom list still shows every domain.
    await expectDomainLinks(only, [ONLY_DOMAIN]);
  });

  test("[Positive] 3. The repository page lists every custom domain in order (H14)", async ({
    page,
  }, testInfo) => {
    test.setTimeout(180_000);
    await openStubbedHome(page);
    await stepMultiRepoPage(page);
    await captureThemes(page, testInfo, "step3-repo-page-1440x900");
  });

  test("[Positive] 4. The latest deployment's general info lists the build's domains (H9, H14)", async ({
    page,
  }, testInfo) => {
    test.setTimeout(180_000);
    await openStubbedHome(page);
    await openMultiRepoPage(page);

    const latestBuild = page.getByRole("button").filter({ hasText: MULTI_BUILD_ID }).first();
    await latestBuild.getByText(MULTI_BUILD_ID).click();
    await expect(page).toHaveURL(new RegExp(`/deployment-logs/${MULTI_BUILD_ID}(?:[/?#]|$)`), {
      timeout: 30_000,
    });
    await expect(page.getByRole("heading", { name: "General information" })).toBeVisible({
      timeout: 30_000,
    });
    // H9 (display), H14: the build's own list, every domain its own link, in order.
    await expect(page.getByText(LABEL_TEXT, { exact: true })).toBeVisible();
    await expectDomainLinks(page, MULTI_DOMAINS);
    await captureThemes(page, testInfo, "step4-general-info-1440x900");
  });

  test("[Positive] 5. Settings offers the plural domain choices (C18)", async ({ page }) => {
    test.setTimeout(180_000);
    await openStubbedHome(page);
    await openMultiRepoPage(page);

    // On mobile the "Configure" label is hidden; the button keeps its settings icon.
    await page.locator("button:has(svg.lucide-settings)").first().click();
    const dialog = page.getByRole("dialog", { name: "Deployment Settings" });
    await expect(dialog).toBeVisible({ timeout: 15_000 });
    // C18: both choices read the plural English texts from release.deployment.details.
    await expect(dialog.getByRole("radio", { name: DOMAIN_BOTH_TEXT, exact: true })).toBeVisible();
    await expect(
      dialog.getByRole("radio", { name: DOMAIN_CUSTOM_TEXT, exact: true }),
    ).toBeVisible();
  });
});

test.describe("Several custom domains per repository (#304), mobile", () => {
  test.use({ viewport: MOBILE });

  test("[Positive] 6. At 390x844 every link is visible and wraps without horizontal scrolling (S3)", async ({
    page,
  }, testInfo) => {
    test.setTimeout(240_000);
    projectItemId();

    // Step 1 again at 390x844.
    await stepHomeCards(page);
    // S3: links wrap (break-all) instead of widening the page.
    await expectNoHorizontalScroll(page);
    await captureThemes(page, testInfo, "step6-home-390x844");

    // Step 3 again at 390x844.
    await stepMultiRepoPage(page);
    // S3: links wrap (break-all) instead of widening the page.
    await expectNoHorizontalScroll(page);
    await captureThemes(page, testInfo, "step6-repo-page-390x844");
  });
});
