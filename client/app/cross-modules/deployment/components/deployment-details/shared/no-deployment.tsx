import { Button } from "@/components/ui-kits/button/button";
import { GitBranch } from "lucide-react";
import { useNavigate } from "react-router";
import { useProjectStore } from "@/store/project.store";
import { useT } from "@seliseblocks/genesis-os";

export const NoDeploymentAvailable = () => {
  const { t } = useT("release.deployment.details");
  const navigate = useNavigate();
  const tenantGroupId = useProjectStore().selectedProject?.tenantGroupId || "";

  return (
    <div className="mx-auto pb-8">
      <div className="mt-2 space-y-2">
        <div
          data-card=""
          className="flex h-auto flex-col items-center justify-center gap-6 self-stretch rounded-sm border border-border-default bg-background px-6 py-12"
        >
          <div className="space-y-4 text-center">
            <div className="mx-auto flex h-16 w-16 items-center justify-center rounded-full bg-primary/10">
              <GitBranch className="h-8 w-8 text-primary" />
            </div>
            <div className="space-y-2">
              <h3 className="text-lg font-semibold text-high-emphasis">
                {t("NO_DEPLOYMENT.TITLE")}
              </h3>
              <p className="max-w-md text-sm text-muted-foreground">
                {t("NO_DEPLOYMENT.DESCRIPTION")}
              </p>
            </div>
            <Button
              onClick={() => navigate(`/app/project/${tenantGroupId}/environments`)}
              size={"sm"}
            >
              {t("NO_DEPLOYMENT.GO_TO_OVERVIEW")}
            </Button>
          </div>
        </div>
      </div>
    </div>
  );
};
