import { fireEvent, render, screen, waitFor } from "@testing-library/react";
import { MemoryRouter, useLocation } from "react-router";
import { beforeEach, describe, expect, it, vi } from "vitest";
import type { ReactNode } from "react";

const state = vi.hoisted(() => ({
  start: vi.fn(),
  setProject: vi.fn(),
  setGroup: vi.fn(),
  errorToast: vi.fn(),
}));
vi.mock("@/hooks/use-toast", () => ({ showErrorToast: state.errorToast }));
vi.mock("@seliseblocks/genesis-os", () => ({
  AppShell: ({ children, onOpenCommands }: { children: ReactNode; onOpenCommands: () => void }) => (
    <>
      <button onClick={onOpenCommands}>Search or jump to</button>
      {children}
    </>
  ),
  CommandPalette: ({
    open,
    onOpenChange,
    onEnterEnvironment,
  }: {
    open: boolean;
    onOpenChange: (open: boolean) => void;
    onEnterEnvironment: (project: unknown) => void;
  }) =>
    open ? (
      <div role="dialog">
        <button onClick={() => onOpenChange(false)}>Close</button>
        <button
          onClick={() =>
            onEnterEnvironment({
              itemId: "production",
              tenantId: "prod-tenant",
              tenantGroupId: "release-project",
            })
          }
        >
          Enter production
        </button>
      </div>
    ) : null,
  matchesShortcut: (event: KeyboardEvent) => event.key === "k" && (event.ctrlKey || event.metaKey),
  resolveSharedCommands: () => ({ all: [], elsewhere: [] }),
  useCommandLayer: () => "dashboard",
  useGetProjects: () => ({ data: [] }),
  useNavSections: () => [],
  useProjectStore: () => ({
    selectedProject: null,
    selectedTenantGroup: "release-project",
    setSelectedProject: state.setProject,
    setTenantGroup: state.setGroup,
  }),
  useStartImpersonation: () => ({ mutateAsync: state.start }),
  useThemePaletteActions: () => [],
  useT: () => ({ t: (key: string) => key }),
}));
import { ReleaseAppShell } from "./release-app-shell";

function Location() {
  return <output>{useLocation().pathname}</output>;
}
const setup = () =>
  render(
    <MemoryRouter initialEntries={["/app/dev/dashboard"]}>
      <ReleaseAppShell>
        <Location />
      </ReleaseAppShell>
    </MemoryRouter>,
  );

beforeEach(() => vi.clearAllMocks());
describe("ReleaseAppShell", () => {
  it("opens from search and toggles with the keyboard shortcut", () => {
    setup();
    fireEvent.click(screen.getByRole("button", { name: "Search or jump to" }));
    expect(screen.getByRole("dialog")).toBeInTheDocument();
    fireEvent.keyDown(window, { key: "k", ctrlKey: true });
    expect(screen.queryByRole("dialog")).not.toBeInTheDocument();
    fireEvent.keyDown(window, { key: "k", metaKey: true });
    expect(screen.getByRole("dialog")).toBeInTheDocument();
  });

  it("waits for a confirmed tenant session before selecting and navigating", async () => {
    let confirm!: () => void;
    state.start.mockImplementation(
      () =>
        new Promise<void>((resolve) => {
          confirm = resolve;
        }),
    );
    setup();
    fireEvent.click(screen.getByRole("button", { name: "Search or jump to" }));
    fireEvent.click(screen.getByRole("button", { name: "Enter production" }));
    fireEvent.click(screen.getByRole("button", { name: "Enter production" }));
    expect(state.start).toHaveBeenCalledTimes(1);
    expect(state.start).toHaveBeenCalledWith({ targeted_tenant_id: "prod-tenant" });
    expect(state.setProject).not.toHaveBeenCalled();
    expect(screen.getByText("/app/dev/dashboard")).toBeInTheDocument();
    confirm();
    await waitFor(() => expect(screen.getByText("/app/production/dashboard")).toBeInTheDocument());
    expect(state.setGroup).toHaveBeenCalledWith("release-project");
    expect(state.setProject).toHaveBeenCalledWith(
      expect.objectContaining({ itemId: "production" }),
    );
  });

  it("keeps the current environment when the session switch fails", async () => {
    state.start.mockRejectedValue(new Error("Session was not confirmed"));
    setup();
    fireEvent.click(screen.getByRole("button", { name: "Search or jump to" }));
    fireEvent.click(screen.getByRole("button", { name: "Enter production" }));
    await waitFor(() => expect(state.errorToast).toHaveBeenCalled());
    expect(state.setProject).not.toHaveBeenCalled();
    expect(screen.getByText("/app/dev/dashboard")).toBeInTheDocument();
  });
});
