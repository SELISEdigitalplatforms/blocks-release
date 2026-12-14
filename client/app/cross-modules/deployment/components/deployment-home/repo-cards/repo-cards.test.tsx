import {
  createEvent,
  fireEvent,
  screen,
  waitFor,
  within,
} from "@testing-library/react";
import { beforeEach, describe, expect, it, vi } from "vitest";
import { renderWithProviders } from "@/test-utils/test-providers/render";
import {
  useRepoAndGitBranchMatch,
  useValidateAuthorization,
} from "@/cross-modules/deployment/hooks/use-github-info";
import { RepoCards, type IRepoResponse } from "./repo-cards";
import { RepositoryAccessModal } from "./repository-access-modal";

vi.mock("@/cross-modules/deployment/hooks/use-github-info", () => ({
  useRepoAndGitBranchMatch: vi.fn(),
  useValidateAuthorization: vi.fn(),
}));

const repo = {
  itemId: "r1",
  repoName: "acme/app",
  repoUrl: "https://github.com/acme/app",
  defaultDeploymentUrl: "https://app.dev",
  customDeploymentUrl: null,
  lastDeploymentDate: "2024-01-01T00:00:00Z",
  lastDeploymentStatus: "Succeeded",
  deploymentType: "auto",
  deploySettings: {},
} as unknown as IRepoResponse;

describe("RepoCards", () => {
  beforeEach(() => {
    vi.mocked(useRepoAndGitBranchMatch).mockReturnValue({
      refetch: vi.fn().mockResolvedValue({ data: { isSuccess: true } }),
    } as never);
    vi.mocked(useValidateAuthorization).mockReturnValue({
      data: { isSuccess: true },
      refetch: vi.fn(),
    } as never);
  });

  it("renders the repository card", () => {
    const { container } = renderWithProviders(<RepoCards repo={repo} />, {
      route: "/app/deployment",
    });
    expect(container.textContent).toContain("acme/app");
  });

  it("opens the branch verification modal when authorization succeeds", async () => {
    vi.mocked(useValidateAuthorization).mockReturnValue({
      data: { isSuccess: true },
      refetch: vi.fn().mockResolvedValue({ data: { isSuccess: true } }),
    } as never);
    renderWithProviders(<RepoCards repo={repo} />, { route: "/app/deployment" });
    fireEvent.click(screen.getByText(/Deploys for/));
    await waitFor(() =>
      expect(screen.getByText("Please wait…")).toBeInTheDocument(),
    );
  });

  it("opens the repository access modal when authorization fails", async () => {
    vi.mocked(useValidateAuthorization).mockReturnValue({
      data: { isSuccess: false },
      refetch: vi.fn().mockResolvedValue({ data: { isSuccess: false } }),
    } as never);
    renderWithProviders(<RepoCards repo={repo} />, { route: "/app/deployment" });
    fireEvent.click(screen.getByText(/Deploys for/));
    await waitFor(() =>
      expect(screen.getByText("Repository access denied")).toBeInTheDocument(),
    );
  });

  it("ignores clicks that originate on a link inside the card", () => {
    const refetchAuthorization = vi.fn();
    vi.mocked(useValidateAuthorization).mockReturnValue({
      data: { isSuccess: true },
      refetchAuthorization,
      refetch: refetchAuthorization,
    } as never);
    renderWithProviders(<RepoCards repo={repo} />, { route: "/app/deployment" });
    // Clicking the repo URL link should not start the auth check.
    fireEvent.click(screen.getByText("https://github.com/acme/app"));
    expect(refetchAuthorization).not.toHaveBeenCalled();
  });

  it("renders a custom deployment url and N/A repo url", () => {
    renderWithProviders(
      <RepoCards
        repo={
          {
            ...repo,
            repoUrl: "",
            defaultDeploymentUrl: null,
            customDeploymentUrl: "https://custom.example.com",
          } as never
        }
      />,
      { route: "/app/deployment" },
    );
    expect(
      screen.getByText("https://custom.example.com"),
    ).toBeInTheDocument();
  });

  it("shows every custom domain as its own copyable link, in list order (H14, S3)", () => {
    renderWithProviders(
      <RepoCards
        repo={{
          ...repo,
          customDeploymentUrl: "https://a.example.com",
          customDeploymentUrls: [
            "https://a.example.com",
            "https://b.example.com",
            "https://c.example.com",
          ],
        }}
      />,
      { route: "/app/deployment" },
    );
    expect(screen.getByText("Custom Deployment URLs")).toBeInTheDocument();
    const links = within(screen.getByTestId("custom-domain-list")).getAllByRole("link");
    expect(links.map((link) => link.getAttribute("href"))).toEqual([
      "https://a.example.com",
      "https://b.example.com",
      "https://c.example.com",
    ]);
    expect(links.map((link) => link.textContent)).toEqual([
      "https://a.example.com",
      "https://b.example.com",
      "https://c.example.com",
    ]);
    // One copy button per domain.
    expect(
      within(screen.getByTestId("custom-domain-list")).getAllByRole("button"),
    ).toHaveLength(3);
  });

  it("shows the single custom domain of an older repository with no list (H15, S4)", () => {
    renderWithProviders(
      <RepoCards repo={{ ...repo, customDeploymentUrl: "https://legacy.example.com" }} />,
      { route: "/app/deployment" },
    );
    const links = within(screen.getByTestId("custom-domain-list")).getAllByRole("link");
    expect(links).toHaveLength(1);
    expect(links[0]).toHaveAttribute("href", "https://legacy.example.com");
  });

  it("shows N/A when the repository has no custom domain (S1)", () => {
    renderWithProviders(<RepoCards repo={{ ...repo, customDeploymentUrls: [] }} />, {
      route: "/app/deployment",
    });
    expect(screen.queryByTestId("custom-domain-list")).not.toBeInTheDocument();
    expect(screen.getByTestId("custom-domain-list-empty")).toHaveTextContent("N/A");
  });

  it("shows the default domain as not deployed when the repository deploys to its custom domain only", () => {
    renderWithProviders(
      <RepoCards
        repo={{
          ...repo,
          customDeploymentUrl: "https://custom.example.com",
          isCustomDomainOnly: true,
        }}
      />,
      { route: "/app/deployment" },
    );
    expect(screen.getByTestId("custom-domain-only-target")).toHaveTextContent(
      "https://app.dev",
    );
    expect(screen.getByText("Not deployed: custom domains only")).toBeInTheDocument();
    expect(screen.getByText("https://app.dev").closest("a")).toBeNull();
  });

  it("keeps the default domain live when the flag is set but no custom domain exists", () => {
    renderWithProviders(
      <RepoCards repo={{ ...repo, isCustomDomainOnly: true }} />,
      { route: "/app/deployment" },
    );
    expect(screen.queryByTestId("custom-domain-only-target")).not.toBeInTheDocument();
    expect(screen.getByText("https://app.dev").closest("a")).toHaveAttribute(
      "href",
      "https://app.dev",
    );
  });

  it("proceeds to branch verification after a successful retry", async () => {
    const refetch = vi
      .fn()
      .mockResolvedValueOnce({ data: { isSuccess: false } })
      .mockResolvedValue({ data: { isSuccess: true } });
    vi.mocked(useValidateAuthorization).mockReturnValue({
      data: { isSuccess: false },
      refetch,
    } as never);
    renderWithProviders(<RepoCards repo={repo} />, { route: "/app/deployment" });
    fireEvent.click(screen.getByText(/Deploys for/));
    // Access modal opens; retry now authorizes and advances to the branch modal.
    fireEvent.click(await screen.findByRole("button", { name: /Retry/i }));
    await waitFor(() =>
      expect(screen.getByText("Please wait…")).toBeInTheDocument(),
    );
  });

  it("renders the no-build badge when no deployment status is present", () => {
    renderWithProviders(
      <RepoCards
        repo={{ ...repo, lastDeploymentStatus: null, deploymentType: "" } as never}
      />,
      { route: "/app/deployment" },
    );
    expect(screen.getByText("No build")).toBeInTheDocument();
    expect(screen.getAllByText("N/A").length).toBeGreaterThan(0);
  });

  it("opens the branch verification modal when Enter is pressed on the card", async () => {
    vi.mocked(useValidateAuthorization).mockReturnValue({
      data: { isSuccess: true },
      refetch: vi.fn().mockResolvedValue({ data: { isSuccess: true } }),
    } as never);
    renderWithProviders(<RepoCards repo={repo} />, { route: "/app/deployment" });
    fireEvent.keyDown(screen.getByRole("button", { name: /Deploys for/ }), {
      key: "Enter",
    });
    await waitFor(() =>
      expect(screen.getByText("Please wait…")).toBeInTheDocument(),
    );
  });

  it("opens the card with Space and stops the page scrolling", async () => {
    vi.mocked(useValidateAuthorization).mockReturnValue({
      data: { isSuccess: true },
      refetch: vi.fn().mockResolvedValue({ data: { isSuccess: true } }),
    } as never);
    renderWithProviders(<RepoCards repo={repo} />, { route: "/app/deployment" });
    const card = screen.getByRole("button", { name: /Deploys for/ });
    const space = createEvent.keyDown(card, { key: " " });
    fireEvent(card, space);
    expect(space.defaultPrevented).toBe(true);
    await waitFor(() =>
      expect(screen.getByText("Please wait…")).toBeInTheDocument(),
    );
  });

  it("ignores keys other than Enter and Space on the card", () => {
    const refetchAuthorization = vi.fn();
    vi.mocked(useValidateAuthorization).mockReturnValue({
      data: { isSuccess: true },
      refetch: refetchAuthorization,
    } as never);
    renderWithProviders(<RepoCards repo={repo} />, { route: "/app/deployment" });
    const card = screen.getByRole("button", { name: /Deploys for/ });
    const escape = createEvent.keyDown(card, { key: "Escape" });
    fireEvent(card, escape);
    expect(escape.defaultPrevented).toBe(false);
    expect(refetchAuthorization).not.toHaveBeenCalled();
  });

  it("ignores a keydown that originates on a link inside the card", () => {
    const refetchAuthorization = vi.fn();
    vi.mocked(useValidateAuthorization).mockReturnValue({
      data: { isSuccess: true },
      refetch: refetchAuthorization,
    } as never);
    renderWithProviders(<RepoCards repo={repo} />, { route: "/app/deployment" });
    // Enter on the repo URL link belongs to the link, not to the card.
    fireEvent.keyDown(
      screen.getByRole("link", { name: "https://github.com/acme/app" }),
      { key: "Enter" },
    );
    expect(refetchAuthorization).not.toHaveBeenCalled();
  });
});

describe("RepositoryAccessModal", () => {
  it("renders when open and shows a failure notice on denied retry", async () => {
    const refetch = vi.fn().mockResolvedValue({ data: { isSuccess: false } });
    renderWithProviders(
      <RepositoryAccessModal
        isOpen
        onOpenChange={vi.fn()}
        onAuthorized={vi.fn()}
        refetchAuthorization={refetch}
      />,
    );
    fireEvent.click(screen.getByRole("button", { name: /Retry/i }));
    await waitFor(() =>
      expect(
        screen.getByText(/Authorization still denied/i),
      ).toBeInTheDocument(),
    );
  });

  it("calls onAuthorized when the retry succeeds", async () => {
    const onAuthorized = vi.fn();
    const refetch = vi.fn().mockResolvedValue({ data: { isSuccess: true } });
    renderWithProviders(
      <RepositoryAccessModal
        isOpen
        onOpenChange={vi.fn()}
        onAuthorized={onAuthorized}
        refetchAuthorization={refetch}
      />,
    );
    fireEvent.click(screen.getByRole("button", { name: /Retry/i }));
    await waitFor(() => expect(onAuthorized).toHaveBeenCalled());
  });

  it("opens the Blocks OS repositories page from Manage repositories", () => {
    const openSpy = vi.spyOn(window, "open").mockImplementation(() => null);
    renderWithProviders(
      <RepositoryAccessModal
        isOpen
        onOpenChange={vi.fn()}
        onAuthorized={vi.fn()}
        refetchAuthorization={vi.fn().mockResolvedValue({ data: {} })}
      />,
    );
    fireEvent.click(
      screen.getByRole("button", { name: /Manage repositories/i }),
    );
    expect(openSpy).toHaveBeenCalled();
    openSpy.mockRestore();
  });
});
