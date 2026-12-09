import { fireEvent, screen, within } from "@testing-library/react";
import { describe, expect, it, vi } from "vitest";
import { renderWithProviders } from "@/test-utils/test-providers/render";
import { CustomDomainList } from "./custom-domain-list";

const EMPTY_TEXT = "N/A";

const renderList = (target: Parameters<typeof CustomDomainList>[0]["target"], linkClassName = "text-blue-600") =>
  renderWithProviders(
    <CustomDomainList target={target} emptyText={EMPTY_TEXT} linkClassName={linkClassName} />,
  );

const links = () => within(screen.getByTestId("custom-domain-list")).getAllByRole("link");

describe("CustomDomainList", () => {
  it.each([
    ["no target", undefined],
    ["an empty list and no single field", { customDeploymentUrls: [], customDeploymentUrl: null }],
    ["an empty single field", { customDeploymentUrl: "" }],
    ["the N/A placeholder", { customDeploymentUrl: "N/A" }],
  ])("shows the given empty text for %s (S1)", (_label, target) => {
    renderList(target);
    expect(screen.queryByTestId("custom-domain-list")).not.toBeInTheDocument();
    expect(screen.queryByRole("link")).not.toBeInTheDocument();
    const empty = screen.getByTestId("custom-domain-list-empty");
    expect(empty).toHaveTextContent(EMPTY_TEXT);
    expect(empty).toHaveClass("block", "truncate", "text-sm");
  });

  it("adds the view's extra class to the empty text", () => {
    renderWithProviders(
      <CustomDomainList
        target={null}
        emptyText={EMPTY_TEXT}
        linkClassName="text-blue-600"
        emptyClassName="font-medium"
      />,
    );
    expect(screen.getByTestId("custom-domain-list-empty")).toHaveClass("font-medium");
  });

  it("shows one copyable link for one listed domain (S2)", () => {
    renderList({ customDeploymentUrls: ["https://one.example.com"] });
    const [link] = links();
    expect(links()).toHaveLength(1);
    expect(link).toHaveAttribute("href", "https://one.example.com");
    expect(link).toHaveAttribute("target", "_blank");
    expect(link).toHaveAttribute("rel", "noopener noreferrer");
    expect(link).toHaveAccessibleName("https://one.example.com");
    expect(within(screen.getByTestId("custom-domain-list")).getAllByRole("button")).toHaveLength(1);
  });

  it("shows every domain as its own copyable link, in list order, wrapping (S3)", () => {
    const domains = ["https://a.example.com", "https://b.example.com", "https://c.example.com"];
    renderList({ customDeploymentUrls: domains, customDeploymentUrl: domains[0] }, "text-primary");

    expect(screen.getByTestId("custom-domain-list")).toHaveClass("space-y-1");
    expect(links().map((link) => link.getAttribute("href"))).toEqual(domains);
    expect(links().map((link) => link.textContent)).toEqual(domains);
    for (const link of links()) {
      expect(link).toHaveClass("block", "break-all", "text-sm", "text-primary", "hover:underline");
      expect(link).not.toHaveClass("truncate");
    }
    expect(within(screen.getByTestId("custom-domain-list")).getAllByRole("button")).toHaveLength(3);
  });

  it("shows the single field of an older record with no list (S4)", () => {
    renderList({ customDeploymentUrl: "https://legacy.example.com" });
    expect(links()).toHaveLength(1);
    expect(links()[0]).toHaveAttribute("href", "https://legacy.example.com");
  });

  it("keeps a link click from reaching the parent, so a card does not open", () => {
    const onParentClick = vi.fn();
    renderWithProviders(
      <div onClick={onParentClick}>
        <CustomDomainList
          target={{ customDeploymentUrls: ["https://a.example.com"] }}
          emptyText={EMPTY_TEXT}
          linkClassName="text-blue-600"
        />
      </div>,
    );
    fireEvent.click(links()[0]);
    expect(onParentClick).not.toHaveBeenCalled();
  });
});
