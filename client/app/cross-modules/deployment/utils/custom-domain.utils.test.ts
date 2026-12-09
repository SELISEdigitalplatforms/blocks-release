import { describe, expect, it } from "vitest";
import { customDomains, hasCustomDomain, isCustomDomainOnly } from "./custom-domain.utils";

describe("customDomains", () => {
  it("returns every listed domain in list order", () => {
    expect(
      customDomains({
        customDeploymentUrls: ["https://a.example.com", "https://b.example.com", "https://c.example.com"],
        customDeploymentUrl: "https://a.example.com",
      }),
    ).toEqual(["https://a.example.com", "https://b.example.com", "https://c.example.com"]);
  });

  it("prefers the list over the single field", () => {
    expect(
      customDomains({
        customDeploymentUrls: ["https://b.example.com"],
        customDeploymentUrl: "https://a.example.com",
      }),
    ).toEqual(["https://b.example.com"]);
  });

  it("trims entries and drops blank and \"N/A\" entries", () => {
    expect(
      customDomains({ customDeploymentUrls: [" https://a.example.com ", "", "   ", "N/A"] }),
    ).toEqual(["https://a.example.com"]);
  });

  it.each([undefined, null, []])("falls back to the single field when the list is %p", (list) => {
    expect(
      customDomains({ customDeploymentUrls: list, customDeploymentUrl: "https://legacy.example.com" }),
    ).toEqual(["https://legacy.example.com"]);
  });

  it("falls back to the single field when every list entry is blank", () => {
    expect(
      customDomains({ customDeploymentUrls: ["", "N/A"], customDeploymentUrl: "https://legacy.example.com" }),
    ).toEqual(["https://legacy.example.com"]);
  });

  it.each([undefined, null, "", "   ", "N/A"])("is empty with no list and a single field of %p", (url) => {
    expect(customDomains({ customDeploymentUrl: url })).toEqual([]);
  });

  it("is empty with no target", () => {
    expect(customDomains(undefined)).toEqual([]);
    expect(customDomains(null)).toEqual([]);
  });
});

describe("hasCustomDomain", () => {
  it("is true for a set custom domain", () => {
    expect(hasCustomDomain({ customDeploymentUrl: "app.example.com" })).toBe(true);
  });

  it("is true for a listed custom domain with no single field", () => {
    expect(hasCustomDomain({ customDeploymentUrls: ["https://app.example.com"] })).toBe(true);
  });

  it.each([undefined, null, "", "   ", "N/A"])("is false for %p", (url) => {
    expect(hasCustomDomain({ customDeploymentUrl: url })).toBe(false);
  });

  it("is false for an empty list and no single field", () => {
    expect(hasCustomDomain({ customDeploymentUrls: [], customDeploymentUrl: null })).toBe(false);
  });

  it("is false with no target", () => {
    expect(hasCustomDomain(undefined)).toBe(false);
  });
});

describe("isCustomDomainOnly", () => {
  it("is true when the flag is on and a custom domain is set", () => {
    expect(
      isCustomDomainOnly({ customDeploymentUrl: "app.example.com", isCustomDomainOnly: true }),
    ).toBe(true);
  });

  it("is true when the flag is on and only the list holds a domain", () => {
    expect(
      isCustomDomainOnly({ customDeploymentUrls: ["https://only.example.com"], isCustomDomainOnly: true }),
    ).toBe(true);
  });

  it("is false when the flag is off or missing, as on older records", () => {
    expect(isCustomDomainOnly({ customDeploymentUrl: "app.example.com", isCustomDomainOnly: false })).toBe(false);
    expect(isCustomDomainOnly({ customDeploymentUrl: "app.example.com" })).toBe(false);
  });

  it("is false when the flag is on but no custom domain is set, so the default is still deployed", () => {
    expect(isCustomDomainOnly({ customDeploymentUrl: null, isCustomDomainOnly: true })).toBe(false);
    expect(
      isCustomDomainOnly({ customDeploymentUrls: [], customDeploymentUrl: null, isCustomDomainOnly: true }),
    ).toBe(false);
  });
});
