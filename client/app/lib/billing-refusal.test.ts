import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { useProjectStore } from "@/store/project.store";
import {
  billingRefusalMessage,
  getSubscriptionUsageUrl,
  isBillingRefusal,
  openSubscriptionUsage,
} from "./billing-refusal";

describe("isBillingRefusal", () => {
  it("is true for billing's message under errors.billing", () => {
    expect(isBillingRefusal({ billing: "Your plan allows 1 build. Upgrade for more." })).toBe(true);
  });

  it("is false for other errors, a blank message, or no object at all", () => {
    expect(isBillingRefusal({ name: "taken" })).toBe(false);
    expect(isBillingRefusal({ billing: "  " })).toBe(false);
    expect(isBillingRefusal({ billing: { code: "billing_denied" } })).toBe(false);
    expect(isBillingRefusal(["Your plan does not allow this operation."])).toBe(false);
    expect(isBillingRefusal("billing")).toBe(false);
    expect(isBillingRefusal(null)).toBe(false);
    expect(isBillingRefusal(undefined)).toBe(false);
  });
});

describe("billingRefusalMessage", () => {
  it("returns billing's message, or undefined for other errors", () => {
    expect(billingRefusalMessage({ billing: "Upgrade needed" })).toBe("Upgrade needed");
    expect(billingRefusalMessage({ message: "x" })).toBeUndefined();
  });
});

describe("subscription usage URL", () => {
  beforeEach(() => useProjectStore.setState({ selectedTenantGroup: null, selectedProject: null }));
  afterEach(() => vi.unstubAllEnvs());

  it("is the selected project's page when a project is selected", () => {
    vi.stubEnv("BLOCKS_OS_URL", "https://os.example.test");
    useProjectStore.setState({ selectedTenantGroup: "group-1" });
    expect(getSubscriptionUsageUrl()).toBe(
      "https://os.example.test/app/project/group-1/subscription-usage",
    );
  });

  it.each(["https://os.example.test/", "https://os.example.test//"])(
    "is built on BLOCKS_OS_URL with trailing slashes trimmed (%s)",
    (osUrl) => {
      vi.stubEnv("BLOCKS_OS_URL", osUrl);
      expect(getSubscriptionUsageUrl()).toBe(
        "https://os.example.test/app/project/subscription-usage",
      );
    },
  );

  it("is null when no OS console URL is configured", () => {
    vi.stubEnv("BLOCKS_OS_URL", "");
    expect(getSubscriptionUsageUrl()).toBeNull();
  });

  it("opens in this tab, and does nothing without a URL", () => {
    const assign = vi.fn();
    const original = window.location;
    Object.defineProperty(window, "location", {
      configurable: true,
      value: { ...original, assign },
    });
    try {
      vi.stubEnv("BLOCKS_OS_URL", "https://os.example.test");
      openSubscriptionUsage();
      expect(assign).toHaveBeenCalledWith("https://os.example.test/app/project/subscription-usage");

      assign.mockClear();
      vi.stubEnv("BLOCKS_OS_URL", "");
      openSubscriptionUsage();
      expect(assign).not.toHaveBeenCalled();
    } finally {
      Object.defineProperty(window, "location", { configurable: true, value: original });
    }
  });
});
