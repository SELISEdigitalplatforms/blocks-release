import { screen, within } from "@testing-library/react";
import { describe, expect, it } from "vitest";
import { renderWithProviders } from "@/test-utils/test-providers/render";
import DeploymentGeneralInfo from "./shared/deployment-general-info";
import { NoDeploymentAvailable } from "./shared/no-deployment";
import { NoRepositoryAvailable } from "./shared/no-repository";
import { ErrorRepository } from "./shared/error-repository";
import { NoBranch } from "./tabs/no-branch";
import ContainerWaiting from "./tabs/sca-waiting-card";

const cardData = {
  repoUrl: "https://github.com/acme/app",
  defaultDeploymentUrl: "https://app.dev",
  customDeploymentUrl: "https://app.custom",
  status: "Succeeded",
  createdDate: "2024-01-01T00:00:00Z",
} as never;

describe("DeploymentGeneralInfo", () => {
  it("renders general info in the success state", () => {
    renderWithProviders(
      <DeploymentGeneralInfo cardData={cardData} isSuccess buildId="b1" />,
    );
    expect(screen.getByText("General information")).toBeInTheDocument();
    expect(screen.getByText("https://github.com/acme/app")).toBeInTheDocument();
    expect(screen.getByText("https://app.dev").closest("a")).toHaveAttribute(
      "href",
      "https://app.dev",
    );
  });

  it("shows the default domain as not deployed for a build that went to its custom domain only", () => {
    renderWithProviders(
      <DeploymentGeneralInfo
        cardData={{ ...(cardData as object), isCustomDomainOnly: true } as never}
        isSuccess
        buildId="b1"
      />,
    );
    expect(screen.getByText("Not deployed: custom domains only")).toBeInTheDocument();
    expect(screen.getByText("https://app.dev").closest("a")).toBeNull();
    expect(screen.getByText("https://app.custom").closest("a")).toHaveAttribute(
      "href",
      "https://app.custom",
    );
  });

  it("shows every custom domain the build carried as its own link, in list order (H9 display, H14)", () => {
    const domains = ["https://a.example.com", "https://b.example.com", "https://c.example.com"];
    renderWithProviders(
      <DeploymentGeneralInfo
        cardData={
          {
            ...(cardData as object),
            customDeploymentUrl: domains[0],
            customDeploymentUrls: domains,
          } as never
        }
        isSuccess
        buildId="b1"
      />,
    );
    expect(screen.getByText("Custom Deployment URLs")).toBeInTheDocument();
    const list = screen.getByTestId("custom-domain-list");
    expect(
      within(list)
        .getAllByRole("link")
        .map((link) => link.getAttribute("href")),
    ).toEqual(domains);
    expect(within(list).getAllByRole("button")).toHaveLength(domains.length);
  });

  it("shows the single custom domain of an older build with no list (H15)", () => {
    renderWithProviders(
      <DeploymentGeneralInfo cardData={cardData} isSuccess buildId="b1" />,
    );
    const links = within(screen.getByTestId("custom-domain-list")).getAllByRole("link");
    expect(links).toHaveLength(1);
    expect(links[0]).toHaveAttribute("href", "https://app.custom");
  });

  it("shows N/A when the build has no custom domain (S1)", () => {
    renderWithProviders(
      <DeploymentGeneralInfo
        cardData={{ ...(cardData as object), customDeploymentUrl: null } as never}
        isSuccess
        buildId="b1"
      />,
    );
    expect(screen.getByTestId("custom-domain-list-empty")).toHaveTextContent("N/A");
  });

  it("renders the loading skeleton", () => {
    const { container } = renderWithProviders(
      <DeploymentGeneralInfo cardData={undefined} isLoading />,
    );
    expect(container.firstChild).toBeTruthy();
  });

  it("renders the error state", () => {
    renderWithProviders(
      <DeploymentGeneralInfo cardData={undefined} isError />,
    );
    expect(
      screen.getByText("Failed to load deployment information"),
    ).toBeInTheDocument();
  });
});

describe("empty/waiting states", () => {
  it("renders NoDeploymentAvailable", () => {
    renderWithProviders(<NoDeploymentAvailable />);
    expect(screen.getByText("No deployments available")).toBeInTheDocument();
  });

  it("renders NoRepositoryAvailable", () => {
    renderWithProviders(<NoRepositoryAvailable />);
    expect(screen.getByText("No repository added")).toBeInTheDocument();
  });

  it("renders ErrorRepository", () => {
    const { container } = renderWithProviders(
      <ErrorRepository refetch={() => {}} />,
    );
    expect(container.firstChild).toBeTruthy();
  });

  it("renders NoBranch with the environment name", () => {
    renderWithProviders(<NoBranch projectEnvironment="dev" />);
    expect(screen.getByText("No Repository available")).toBeInTheDocument();
  });

  it("renders the SCA container-waiting card", () => {
    renderWithProviders(<ContainerWaiting type="container" />);
    expect(screen.getByText("Container Image Scan")).toBeInTheDocument();
  });

  it("renders the SCA overall-waiting card", () => {
    renderWithProviders(<ContainerWaiting type="overall" />);
    expect(
      screen.getByText("Software Composition Analysis"),
    ).toBeInTheDocument();
  });
});
