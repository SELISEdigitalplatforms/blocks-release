import { ReleaseAppShell, useReleaseCommands } from "./release-app-shell";
import { Outlet, useSearchParams } from "react-router";
import {
  ConsolePage,
  GreetingLine,
  ImpersonationChecker,
  ImpersonationTerminator,
  useWorkspaceCityPreference,
} from "@seliseblocks/genesis-os";

/** The console shell: genesis-os's top bar (no sidebar) over the frosted frame. */
export function ReleaseConsoleLayout() {
  return (
    <ImpersonationChecker>
      <ImpersonationTerminator>
        <ReleaseAppShell>
          <div className="frost-backdrop frost-scope flex min-h-full flex-col">
            <Outlet />
          </div>
        </ReleaseAppShell>
      </ImpersonationTerminator>
    </ImpersonationChecker>
  );
}

/** `/app/console`: the environment filter lives in `?environment=`, the city choice in storage. */
export function ReleaseConsolePage() {
  const openCommands = useReleaseCommands();
  const [params, setParams] = useSearchParams();
  const { visible, setVisible } = useWorkspaceCityPreference();
  const setFilter = (environment?: string) =>
    setParams(
      (prev) => {
        const next = new URLSearchParams(prev);
        if (environment) next.set("environment", environment);
        else next.delete("environment");
        return next;
      },
      { replace: true },
    );

  return (
    <ConsolePage
      greeting={<GreetingLine />}
      onOpenCommands={openCommands}
      canCreateProject
      environmentFilter={params.get("environment") ?? undefined}
      onEnvironmentFilterChange={setFilter}
      onClearEnvironmentFilter={() => setFilter(undefined)}
      showCity={visible}
      onHideCity={() => setVisible(false)}
    />
  );
}
