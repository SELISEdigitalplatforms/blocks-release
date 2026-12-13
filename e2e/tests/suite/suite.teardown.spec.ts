import { test } from "@playwright/test";
import { deleteCreatedProject } from "../../support/create-and-delete-project";
import { ensureAuthenticated } from "../../support/login-helper";
import {
  clearReleaseProject,
  clearReleaseSession,
  readReleaseProject,
} from "../../support/release-project";
import { shouldDeleteSharedProject } from "../../support/run-outcome";

test.describe("release suite teardown", () => {
  test("delete shared project when all suite tests passed", async ({ page }) => {
    test.setTimeout(300_000);

    const fixture = readReleaseProject();
    if (!fixture) return;

    if (!shouldDeleteSharedProject()) {
      console.log(
        `[e2e] Keeping project "${fixture.projectName}" on the console ` +
          "(a test failed or E2E_KEEP_PROJECT=1).",
      );
      return;
    }

    await ensureAuthenticated(page);
    const deleted = await deleteCreatedProject(page, fixture.projectName, {
      itemId: fixture.itemId,
    });

    clearReleaseProject();
    clearReleaseSession();

    if (!deleted) {
      console.log(
        `[e2e] Project "${fixture.projectName}" was not deleted automatically — ` +
          "remove it manually from the console if needed.",
      );
    }
  });
});
