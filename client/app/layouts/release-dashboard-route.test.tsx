import { render, screen } from "@testing-library/react";
import { MemoryRouter, Route, Routes } from "react-router";
import { describe, expect, it, vi } from "vitest";
import type { ReactNode } from "react";

vi.mock("@seliseblocks/genesis-os", () => ({
  useFilteredMenus: (menus: unknown) => menus,
  ImpersonationChecker: ({ children }: { children: ReactNode }) => (
    <div data-testid="session-check">{children}</div>
  ),
  ImpersonationSynchronizer: ({ children }: { children: ReactNode }) => (
    <div data-testid="session-sync">{children}</div>
  ),
  RightSidePanelProvider: ({ children }: { children: ReactNode }) => children,
}));
vi.mock("./release-app-shell", () => ({
  ReleaseAppShell: ({
    children,
    navigationMenus,
  }: {
    children: ReactNode;
    navigationMenus: { type: string; id: string; name?: string; path?: string }[];
  }) => (
    <div data-testid="shell" data-scope="dashboard">
      <nav>
        {navigationMenus
          .filter((menu) => menu.type === "menu")
          .map((menu) => (
            <a key={menu.id} href={menu.path}>
              {menu.name}
            </a>
          ))}
      </nav>
      {children}
    </div>
  ),
}));
vi.mock("@/hooks/use-navigation-menus", () => ({
  useNavigationMenus: () => [
    { type: "menu", id: "overview", name: "Overview", path: "/app/dashboard" },
    { type: "separator", id: "services" },
    { type: "menu", id: "deployment", name: "Deployment", path: "/app/deployment" },
  ],
}));
import { ReleaseDashboardRoute } from "./release-dashboard-route";

describe("ReleaseDashboardRoute", () => {
  it("keeps environment navigation and session guards around the new shell", () => {
    render(
      <MemoryRouter initialEntries={["/app/environment-one/dashboard"]}>
        <Routes>
          <Route path="/app/:itemId" element={<ReleaseDashboardRoute />}>
            <Route path="dashboard" element={<h1>Dashboard content</h1>} />
          </Route>
        </Routes>
      </MemoryRouter>,
    );
    expect(screen.getByRole("link", { name: "Overview" })).toHaveAttribute(
      "href",
      "/app/environment-one/dashboard",
    );
    expect(screen.getByRole("link", { name: "Deployment" })).toHaveAttribute(
      "href",
      "/app/environment-one/deployment",
    );
    expect(screen.getByTestId("shell")).toHaveAttribute("data-scope", "dashboard");
    expect(screen.getByTestId("session-check")).toContainElement(
      screen.getByTestId("session-sync"),
    );
    expect(screen.getByTestId("session-sync")).toContainElement(
      screen.getByRole("heading", { name: "Dashboard content" }),
    );
  });

  it("returns to the console when no environment is in the URL", () => {
    render(
      <MemoryRouter initialEntries={["/dashboard"]}>
        <Routes>
          <Route path="/dashboard" element={<ReleaseDashboardRoute />} />
          <Route path="/app/console" element={<h1>Console</h1>} />
        </Routes>
      </MemoryRouter>,
    );
    expect(screen.getByRole("heading", { name: "Console" })).toBeInTheDocument();
    expect(screen.queryByTestId("shell")).not.toBeInTheDocument();
  });
});
