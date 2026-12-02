import {
  createContext,
  useContext,
  useCallback,
  useEffect,
  useMemo,
  useRef,
  useState,
  type ReactNode,
} from "react";
import { useNavigate, useParams } from "react-router";
import {
  AppShell,
  CommandPalette,
  matchesShortcut,
  resolveSharedCommands,
  useCommandLayer,
  useGetProjects,
  useNavSections,
  useProjectStore,
  useStartImpersonation,
  useThemePaletteActions,
  useT,
  type IProject,
} from "@seliseblocks/genesis-os";
import type { Menu } from "@seliseblocks/genesis-os/types";
import { showErrorToast } from "@/hooks/use-toast";

const ReleaseCommandsContext = createContext<() => void>(() => undefined);
export const useReleaseCommands = () => useContext(ReleaseCommandsContext);

/** The sidebar and palette share one filtered menu model and one environment-switch flow. */
export function ReleaseAppShell({
  children,
  navigationMenus,
}: {
  children: ReactNode;
  navigationMenus?: Menu[];
}) {
  const [open, setOpen] = useState(false);
  const layer = useCommandLayer();
  const { itemId } = useParams();
  const navigate = useNavigate();
  const { t } = useT("release.shared");
  const sections = useNavSections(navigationMenus ?? [], { scope: "dashboard" });
  const { selectedProject, selectedTenantGroup, setSelectedProject, setTenantGroup } =
    useProjectStore();
  const { mutateAsync: startImpersonation } = useStartImpersonation();
  const switching = useRef(false);
  const { data: environments } = useGetProjects({
    enabled: open && !!selectedTenantGroup,
    tenantGroupId: selectedTenantGroup ?? undefined,
  });
  const actions = useThemePaletteActions();
  const commands = useMemo(
    () => ({
      ...resolveSharedCommands(layer),
      scope: {
        layer,
        itemId,
        tenantGroupId: selectedTenantGroup ?? undefined,
        projectName: selectedProject?.name,
        environmentName: selectedProject?.environment,
      },
    }),
    [layer, itemId, selectedTenantGroup, selectedProject],
  );

  const enterEnvironment = useCallback(
    async (project: IProject) => {
      if (project.isDisabled || switching.current || project.itemId === itemId) return;
      switching.current = true;
      try {
        await startImpersonation({ targeted_tenant_id: project.tenantId });
        setTenantGroup(project.tenantGroupId);
        setSelectedProject(project);
        navigate(`/app/${project.itemId}/dashboard`);
      } catch (errors) {
        showErrorToast({ title: t("SHELL.SWITCH_FAILED"), errors });
      } finally {
        switching.current = false;
      }
    },
    [itemId, startImpersonation, setTenantGroup, setSelectedProject, navigate, t],
  );

  useEffect(() => {
    const onKeyDown = (event: KeyboardEvent) => {
      if (event.repeat || event.isComposing) return;
      if (matchesShortcut(event, { mod: true, key: "k" })) {
        event.preventDefault();
        setOpen((value) => !value);
      }
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, []);

  return (
    <ReleaseCommandsContext.Provider value={() => setOpen(true)}>
      <AppShell
        navigationMenus={navigationMenus}
        navScope="dashboard"
        onOpenCommands={() => setOpen(true)}
        onEnterEnvironment={enterEnvironment}
      >
        {children}
      </AppShell>
      <CommandPalette
        open={open}
        onOpenChange={setOpen}
        layer={layer}
        commands={commands}
        sections={sections}
        currentGroupEnvironments={environments}
        selectedTenantGroup={selectedTenantGroup}
        selectedProject={selectedProject}
        onEnterEnvironment={enterEnvironment}
        actions={actions}
        typewriterHints={{
          console: [t("SHELL.SEARCH_PROFILE"), t("SHELL.SEARCH_THEME")],
          project: [t("SHELL.SEARCH_OVERVIEW")],
          dashboard: [t("SHELL.SEARCH_OVERVIEW"), t("SHELL.SEARCH_DEPLOYMENT")],
        }}
      />
    </ReleaseCommandsContext.Provider>
  );
}
