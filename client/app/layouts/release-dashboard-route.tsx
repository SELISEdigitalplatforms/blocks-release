import { Navigate, Outlet, useParams } from "react-router";
import {
  ImpersonationChecker,
  ImpersonationSynchronizer,
  RightSidePanelProvider,
} from "@seliseblocks/genesis-os";
import type { Menu } from "@seliseblocks/genesis-os/types";
import { ReleaseAppShell } from "./release-app-shell";
import { useNavigationMenus } from "@/hooks/use-navigation-menus";

/** Scope `/app/x` paths to the environment in the URL: `/app/{itemId}/x`. */
function scopeToEnvironment(menus: Menu[], itemId: string): Menu[] {
  return menus.map((menu) =>
    menu.type === "separator"
      ? menu
      : {
          ...menu,
          path: menu.path.startsWith("/app/project/")
            ? menu.path
            : menu.path.replace(/^\/app\//, `/app/${itemId}/`),
          children: menu.children && scopeToEnvironment(menu.children, itemId),
        },
  );
}

/** Release's environment routes and guards inside genesis-os's Blocks One shell (`AppShell`). */
export function ReleaseDashboardRoute() {
  const { itemId } = useParams();
  const menus = useNavigationMenus();
  if (!itemId) return <Navigate to="/app/console" replace />;

  return (
    <ImpersonationChecker>
      <ImpersonationSynchronizer>
        <RightSidePanelProvider resizable topOffset={64}>
          <ReleaseAppShell navigationMenus={scopeToEnvironment(menus, itemId)}>
            <div className="frost-backdrop frost-scope relative min-h-full px-5 pb-8 pt-5 sm:px-8 lg:mr-[var(--right-side-panel-width)] lg:pb-10 lg:pt-6">
              <Outlet />
            </div>
          </ReleaseAppShell>
        </RightSidePanelProvider>
      </ImpersonationSynchronizer>
    </ImpersonationChecker>
  );
}
