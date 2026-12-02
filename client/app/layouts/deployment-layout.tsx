import { Outlet } from "react-router";

export function DeploymentLayout() {
  return (
    <main className="min-w-0">
      <Outlet />
    </main>
  );
}
