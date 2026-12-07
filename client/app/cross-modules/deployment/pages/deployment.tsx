/* eslint-disable @typescript-eslint/no-explicit-any */
import { useEffect } from "react";
import { useT } from "@seliseblocks/genesis-os";
import { useNavigate, useSearchParams } from "react-router";
import DeploymentOverview from "@blocks-deployment/components/deployment-home/deployment-overview";
import { useGetAllProjects } from "@/cross-modules/deployment/hooks/use-github-info";
import LoadingSpinner from "@/components/loader-spinner/loader-spinner";
import { toast } from "@/hooks/use-toast";
import { useProjectStore } from "@/store/project.store";
import { useScopedPath } from "@/hooks/use-scoped-path";

const Deployment = () => {
  const { t } = useT("release.deployment.pages");
  const navigate = useNavigate();
  const scoped = useScopedPath();
  // A string, unlike the function useScopedPath returns, is stable across renders.
  const deploymentPath = scoped("deployment");
  const [searchParams] = useSearchParams();
  const projectKey = useProjectStore((s) => s.selectedProject?.tenantId) ?? "";

  useEffect(() => {
    if (searchParams.get("refresh")) {
      void navigate(deploymentPath, { replace: true });
    }
  }, [searchParams, navigate, deploymentPath]);

  const {
    data: apiProjects,
    isPending: loadingProjects,
    isError,
    error,
    refetch,
  } = useGetAllProjects(
    {
      refetchOnMount: true,
      refetchOnWindowFocus: true,
      forceRefresh: true,
    },
    projectKey,
  ) as any;

  if (isError && error) {
    toast({
      variant: "destructive",
      title: t("common:ERROR"),
      description: error?.errors?.Message,
      duration: 3000,
    });
  }

  if (loadingProjects) {
    return <LoadingSpinner variant="overlay" label={t("common:LOADING")} />;
  }

  return <DeploymentOverview projects={apiProjects?.data} refetch={refetch} />;
};

export default Deployment;
