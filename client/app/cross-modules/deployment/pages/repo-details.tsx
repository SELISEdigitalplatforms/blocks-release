import { useT } from "@seliseblocks/genesis-os";
import { Button } from "@/components/ui-kits/button/button";
import { useProjectStore } from "@/store/project.store";
import DeploymentSettingsModal from "@blocks-deployment/components/deployment-details/deployment-settings-modal/deployment-settings-modal";
import DeploymentObservability from "@blocks-deployment/components/deployment-details/shared/deployment-observability";
import { GitBranch, Rocket, Settings } from "lucide-react";
import LoadingSpinner from "@/components/loader-spinner/loader-spinner";
import { useEffect, useMemo, useState } from "react";
import { useNavigate, useParams } from "react-router";

import { BackIconButton } from "@/components/buttons";
import ConfirmationModal from "@/components/confirmation-modal/confirmation-modal";
import { Card, CardContent, CardHeader } from "@/components/ui-kits/card/card";
import { Pagination } from "@/components/ui-kits/pagination/pagination";
import { Dialog, DialogTrigger } from "@/components/ui-kits/dialog/dialog";
import {
  Select,
  SelectContent,
  SelectItem,
  SelectTrigger,
  SelectValue,
} from "@/components/ui-kits/select/select";
import { Separator } from "@/components/ui-kits/separator/separator";
import { Tabs, TabsList, TabsTrigger } from "@/components/ui-kits/tabs/tabs";
import { billingUpgradeAction, toast } from "@/hooks/use-toast";
import { billingRefusalMessage } from "@/lib/billing-refusal";
import { useScopedPath } from "@/hooks/use-scoped-path";
import { formatFullDate } from "@/utils/date.util";
import DeleteDeploymentButton from "@blocks-deployment/components/deployment-details/shared/delete-deployment-button";
import DeploymentStatusIndicator from "@blocks-deployment/components/deployment-details/shared/deployment-status-indicator";
import DeploymentTargetLink from "@blocks-deployment/components/deployment-details/shared/deployment-target-link";
import { IRepoResponse } from "@blocks-deployment/components/deployment-home/repo-cards/repo-cards";
import SecretsTab from "@blocks-deployment/components/deployment-details/tabs/secrets-tab";
import { REPO_DETAILS_PROVIDERS } from "@blocks-deployment/constants/alert.constant";
import {
  useDeleteDeployment,
  useGetRepoDetails,
  useInitialRepoDeployment,
} from "@/cross-modules/deployment/hooks/use-github-info";
import {
  DEPLOYMENT_OPTIONS_DETAILS,
  DEPLOY_TARGET_OPTIONS,
} from "@blocks-deployment/models/deployment-settings";
import { CustomDomainOnlyTarget } from "@blocks-deployment/components/deployment-details/shared/custom-domain-only-target";
import { CustomDomainList } from "@blocks-deployment/components/deployment-details/shared/custom-domain-list";
import { isCustomDomainOnly } from "@blocks-deployment/utils/custom-domain.utils";
import type { IDeploymentStartResponse } from "@blocks-deployment/models/utils";
import {
  webhookRefusalText,
  webhookWarningText,
} from "@blocks-deployment/models/webhook-messages";
import {
  DeploymentFormData,
  IDeployTargetInfo,
  IHttpError,
} from "@blocks-deployment/models/github-info";
import { TabsContent } from "@radix-ui/react-tabs";
import { useQueryState } from "nuqs";
import Alert from "../components/alert/alert";

const REPO_DETAILS_TAB_DETAILS = "REPO_DETAILS.TAB_DETAILS";
const REPO_DETAILS_TAB_ENVIRONMENT_VARIABLES = "REPO_DETAILS.TAB_ENVIRONMENT_VARIABLES";
const REPO_DETAILS_NOT_AVAILABLE = "REPO_DETAILS.NOT_AVAILABLE";

export interface IRepoDetailsResponse {
  /** totalCount is the build count across every page, used to size the history pager. */
  data: {
    repo: IRepoResponse;
    build: IPipeline[];
    totalCount?: number;
    /** Absent from older servers. */
    deployTarget?: IDeployTargetInfo | null;
  };
  message: string | null;
  statusCode: number;
  errors: string[] | null;
  isSuccess: boolean;
}
interface CustomError {
  errors?: { message: string };
  message?: string;
}

export interface IPipelineEvent {
  id: string;
  buildId: string;
  eventType: string;
  message: string;
  eventGroup: string;
  createdAt: string;
  lastUpdateDate: string;
}

export interface IPipeline {
  blocksUserId: string;
  repoId: string;
  repoName: string;
  repoUrl: string;
  commit: string | null;
  branch: string;
  imageName: string;
  status: string;
  eventName: string;
  duration: number;
  buildImageName: string | null;
  pipelineRunName: string;
  html_url: string | null;
  events: IPipelineEvent[];
  itemId: string;
  createdDate: string;
  lastUpdatedDate: string;
  createdBy: string | null;
  language: string | null;
  lastUpdatedBy: string | null;
  organizationIds: string[];
  tags: string[];
  defaultDeploymentUrl: string;
  customDeploymentURL?: string;
  customDeploymentUrl?: string | null;
  /** Every custom domain the build carried, primary first. Absent on older builds. */
  customDeploymentUrls?: string[] | null;
  /** The repository's setting when this build started. Absent on older builds, which deployed to both. */
  isCustomDomainOnly?: boolean;
}

// Details shows a single build, History one page of five. Named so each page size is one
// fact rather than a literal buried in a ternary.
const DETAILS_BUILD_PAGE_SIZE = 1;
const HISTORY_BUILD_PAGE_SIZE = 5;

// The Details tab needs only the newest build; History shows one page of five. Asking
// for a page instead of the whole history is the point of this endpoint's pagination.
function buildPageFor(tabId: string, historyPageNumber: number) {
  return tabId === "history"
    ? { pageNumber: historyPageNumber, pageSize: HISTORY_BUILD_PAGE_SIZE }
    : { pageNumber: 1, pageSize: DETAILS_BUILD_PAGE_SIZE };
}

// History has nothing to show before the first build, so the tab strip there is Details plus
// Environment Variables only. A ?tab=history left over from a deployed repository would
// otherwise select a tab that does not exist and render an empty page.
function preDeployTabFor(tabId: string) {
  return tabId === REPO_DETAILS_PROVIDERS.SECRETS
    ? REPO_DETAILS_PROVIDERS.SECRETS
    : REPO_DETAILS_PROVIDERS.DETAILS;
}

/** The selected project's identifiers, each defaulting to "" while no project is selected. */
function useSelectedProjectInfo() {
  const { selectedProject } = useProjectStore();
  return {
    projectKey: selectedProject?.tenantId || "",
    projectEnvironment: selectedProject?.environment || "",
    projectName: selectedProject?.name || "",
    tenantGroupId: selectedProject?.tenantGroupId || "",
  };
}

export default function RepoDetails() {
  const { t } = useT("release.deployment.pages");
  const navigate = useNavigate();
  const params = useParams();
  const repoId = params.repoId as string;

  const [tabId, setTabId] = useQueryState("tab", { defaultValue: "details" });

  const scoped = useScopedPath();
  // A string, unlike the function useScopedPath returns, is stable across renders.
  const deploymentPath = scoped("deployment");
  const { projectKey, projectEnvironment, projectName, tenantGroupId } =
    useSelectedProjectInfo();

  const [isDeploying, setIsDeploying] = useState(false);
  const [isSettingsModalOpen, setIsSettingsModalOpen] = useState(false);
  const [isModalOpen, setIsModalOpen] = useState(false);
  const [isDeleteModalOpen, setIsDeleteModalOpen] = useState(false);
  const [isDeleting, setIsDeleting] = useState(false);
  const [isDeploymentSettingsForDeploy, setIsDeploymentSettingsForDeploy] =
    useState(false);
  // 1-based, matching the API. Reset whenever the page would otherwise point past the end.
  const [historyPageNumber, setHistoryPageNumber] = useState(1);

  const { mutate: deployManually } = useInitialRepoDeployment();
  const { mutate: deleteDeployment } = useDeleteDeployment();

  const { mutate: initialDeploy, isPending: isInitialDeploying } =
    useInitialRepoDeployment();
  // A "?refresh=true" landing bypasses the cached repo details on the first read. Read once
  // up front so the very first query already skips the cache; the effect below only tidies
  // the URL.
  const [forceRefresh, setForceRefresh] = useState(
    () => new URLSearchParams(globalThis.location.search).get("refresh") === "true",
  );

  const { pageNumber: buildPageNumber, pageSize: buildPageSize } = buildPageFor(
    tabId,
    historyPageNumber,
  );

  const {
    data: repoDetails,
    isLoading,
    isError,
    error,
    dataUpdatedAt,
  } = useGetRepoDetails(repoId, {
    refetchOnMount: true,
    refetchOnWindowFocus: false,
    forceRefresh: forceRefresh,
    pageNumber: buildPageNumber,
    pageSize: buildPageSize,
    pollWhileBuilding: true,
  });

  // Total across every page, not the length of the page in hand - the page is five rows
  // whether or not more follow it, so only the server's count can size the pager.
  const totalBuildCount: number = repoDetails?.data?.totalCount ?? 0;

  // A repository switch has to land on page one, otherwise the new repo opens at whatever
  // page the previous one was left on and reads as an empty history. Adjusted during render
  // rather than in an effect so the reset is applied before the stale page is ever painted.
  const [pagedRepoId, setPagedRepoId] = useState(repoId);
  if (pagedRepoId !== repoId) {
    setPagedRepoId(repoId);
    setHistoryPageNumber(1);
  }

  useEffect(() => {
    const searchParams = new URLSearchParams(globalThis.location.search);
    if (searchParams.get("refresh") === "true") {
      const newUrl = globalThis.location.pathname;
      globalThis.history.replaceState({}, "", newUrl);
    }
  }, []);

  // The forced read is a one-off: once fresh details are in, later reads use the cache again.
  if (repoDetails && forceRefresh) {
    setForceRefresh(false);
  }

  //repo-details switching
  useEffect(() => {
    if (isError && error && typeof error === "object" && "errors" in error) {
      const httpError = error as IHttpError;
      const errorResponse = httpError.errors;

      if (
        errorResponse.data?.repo === null &&
        errorResponse.isSuccess === false
      ) {
        void navigate(deploymentPath);
      }
    }
  }, [isError, error, navigate, deploymentPath]);

  // The repo's branch has no builds to show when the server reports the lookup failed.
  const isBranchMissing =
    (!repoDetails ||
      !repoDetails?.data?.build ||
      !Array.isArray(repoDetails?.data?.build)) &&
    repoDetails?.isSuccess === false;

  const filteredBuilds = useMemo<IPipeline[]>(() => {
    if (isBranchMissing) return [];

    return (
      repoDetails?.data?.build
        .filter((build: IPipeline) => {
          const matchesBranch = build.branch === repoDetails?.data?.repo.branch;
          return matchesBranch;
        })
        .map(
          (build: IPipeline): IPipeline => ({
            ...build,
            events: [],
          }),
        ) ?? []
    );
  }, [repoDetails, isBranchMissing]);

  useEffect(() => {
    if (isBranchMissing) {
      toast({
        title: t("REPO_DETAILS.BRANCH_NOT_FOUND_TITLE"),
        description: t("REPO_DETAILS.BRANCH_NOT_FOUND_DESCRIPTION", {
          branch: projectEnvironment,
        }),
        variant: "default",
      });

      const redirectTimer = setTimeout(() => {
        void navigate(`/app/project/${tenantGroupId}/environments`);
      }, 5000);

      return () => clearTimeout(redirectTimer);
    }
    return undefined;
  }, [repoDetails, isBranchMissing, projectEnvironment, navigate, tenantGroupId, t]);

  const latestBuild = useMemo(() => {
    // Deliberately the RAW, server-sorted list rather than the branch-filtered one. With
    // a single-item Details request, a build whose branch differs from the repo's would be
    // dropped by that filter and leave this panel silently blank - the server has already
    // narrowed to this repo and sorted newest-first, which is what "latest" means here.
    const builds: IPipeline[] | undefined = repoDetails?.data?.build;

    if (!builds) {
      return null;
    }

    const latest = builds.reduce<IPipeline | null>(
      (latest, current) => {
        if (!latest) return current;

        const latestDate = new Date(latest.createdDate);
        const currentDate = new Date(current.createdDate);

        return currentDate > latestDate ? current : latest;
      },
      null,
    );

    return latest;
  }, [repoDetails]);

  const handleGoBack = () => {
    navigate(scoped("deployment"));
  };

  const handleDeploy = (e: React.MouseEvent) => {
    e.stopPropagation();
    setIsDeploymentSettingsForDeploy(true);
    setIsSettingsModalOpen(true);
  };

  const deployTarget = repoDetails?.data?.deployTarget;

  // Until the first success the user may still switch between static site and container, so a
  // repeated deploy goes through the settings dialog again. After that it only asks to confirm.
  const openDeploy = () => {
    if (deployTarget?.staticAvailable && !deployTarget.isLocked) {
      setIsDeploymentSettingsForDeploy(true);
      setIsSettingsModalOpen(true);
      return;
    }
    setIsModalOpen(true);
  };

  const repoName: string = repoDetails?.data?.repo?.repoName ?? "";

  // The deploy went through, but the GitHub webhook is not in the state the deployment mode asks for.
  const showWebhookWarning = (response?: IDeploymentStartResponse) => {
    const warningText = webhookWarningText(response?.warning, repoName);
    if (warningText) {
      toast({
        title: t("REPO_DETAILS.WEBHOOK_WARNING_TITLE"),
        description: warningText,
        variant: "warning",
      });
    }
  };

  // The deployment itself went through, but the opted-in monitor could not be created, or the
  // GitHub webhook is not in the state the mode asks for. The toaster shows one toast at a time,
  // so when both happen they share one toast that names both problems (#279, Q1: B).
  const showDeployFollowUps = (response?: IDeploymentStartResponse) => {
    const monitorError = response?.monitorError;
    const warningText = webhookWarningText(response?.warning, repoName);

    if (monitorError && warningText) {
      toast({
        title: t("REPO_DETAILS.DEPLOYMENT_FOLLOW_UP_TITLE"),
        description: t("REPO_DETAILS.DEPLOYMENT_FOLLOW_UP_DESCRIPTION", {
          monitor: monitorError,
          webhook: warningText,
        }),
        variant: "destructive",
      });
      return;
    }

    if (monitorError) {
      toast({
        title: t("REPO_DETAILS.BLOCKS_MONITOR_TITLE"),
        description: monitorError,
        variant: "destructive",
      });
      return;
    }

    showWebhookWarning(response);
  };

  const handleDeployFromSettings = (deploymentData: DeploymentFormData) => {
    setIsDeploying(true);

    initialDeploy(
      {
        repoId: repoId,
        projectEnv: projectEnvironment,
        projectName: projectName,
        deploymentType: deploymentData.deploymentType,
        hostingProviderId: deploymentData.providerId || "",
        regionId: deploymentData.regionId || "",
        machineConfigId: deploymentData.machineConfigId || "",
        viewInBlocksMonitor: deploymentData.viewInBlocksMonitor ?? false,
        deployTarget: deploymentData.deployTarget,
      },
      {
        onSuccess: (deployResponse) => {
          if (deployResponse && deployResponse.buildId) {
            navigate(
              scoped(`deployment/repo/${repoId}/deployment-live/${deployResponse.buildId}`),
            );
            setIsDeploying(false);
          } else {
            navigate(scoped("deployment"));
            setIsDeploying(false);
          }
          setIsSettingsModalOpen(false);
          setIsDeploymentSettingsForDeploy(false);

          toast({
            title: t("REPO_DETAILS.DEPLOYMENT_STARTED_TITLE"),
            description: t("REPO_DETAILS.DEPLOYMENT_INITIATED_FULL"),
            variant: "success",
          });

          showDeployFollowUps(deployResponse);
        },
        // The dialog stays open with the chosen mode and settings, so the user can switch mode or retry.
        onError: (error: CustomError) => {
          setIsDeploying(false);
          const errorMessage =
            billingRefusalMessage(error?.errors) ||
            webhookRefusalText(error, repoName, { deploy: true }) ||
            error?.errors?.message ||
            error?.message ||
            t("REPO_DETAILS.START_DEPLOYMENT_FAILED");

          toast({
            title: t("REPO_DETAILS.DEPLOYMENT_FAILED_TITLE"),
            description: errorMessage,
            variant: "destructive",
            action: billingUpgradeAction(error?.errors),
          });
        },
      },
    );
  };

  const handleManualDeploy = () => {
    setIsDeploying(true);
    deployManually(
      {
        repoId: repoId,
      },
      {
        onSuccess: (response) => {
          if (response && response.buildId) {
            navigate(
              scoped(`deployment/repo/${repoId}/deployment-live/${response.buildId}`),
            );
            setIsDeploying(false);
          } else {
            navigate(scoped("deployment"));
            setIsDeploying(false);
          }
          setIsModalOpen(false);

          toast({
            title: t("REPO_DETAILS.DEPLOYMENT_STARTED_TITLE"),
            description: t("REPO_DETAILS.DEPLOYMENT_INITIATED"),
            variant: "success",
          });
          showWebhookWarning(response);
        },
        // eslint-disable-next-line @typescript-eslint/no-explicit-any
        onError: (error: any) => {
          setIsDeploying(false);

          toast({
            title: t("REPO_DETAILS.DEPLOYMENT_FAILED_TITLE"),
            description:
              billingRefusalMessage(error?.errors) ??
              webhookRefusalText(error, repoName, { deploy: true }) ??
              error.errors.message,
            variant: "destructive",
            action: billingUpgradeAction(error?.errors),
          });
        },
        onSettled: () => {
          setIsDeploying(false);
        },
      },
    );
  };

  const handleCancel = () => {
    setIsModalOpen(false);
  };

  const handleDeleteCancel = () => {
    setIsDeleteModalOpen(false);
  };

  const handleDeleteDeployment = () => {
    setIsDeleting(true);

    deleteDeployment(repoId, {
      onSuccess: (response) => {
        setIsDeleteModalOpen(false);

        toast({
          title: t("REPO_DETAILS.DELETION_STARTED_TITLE"),
          description:
            response?.message ||
            t("REPO_DETAILS.DELETION_STARTED_DESCRIPTION"),
          variant: "success",
        });
      },
      onError: (error: CustomError) => {
        const errorMessage =
          error?.errors?.message ||
          error?.message ||
          t("REPO_DETAILS.DELETE_FAILED");

        toast({
          title: t("REPO_DETAILS.DELETION_FAILED_TITLE"),
          description: errorMessage,
          variant: "destructive",
        });
      },
      onSettled: () => {
        setIsDeleting(false);
      },
    });
  };

  const confirmationData = {
    dialogTitle: t("REPO_DETAILS.CONFIRM_DEPLOYMENT_TITLE"),
    dialogSubtitle: (
      <>
        {t("REPO_DETAILS.CONFIRM_DEPLOYMENT_QUESTION")}
        <br />
        <br />
      </>
    ),
    confirmButton: t("REPO_DETAILS.DEPLOY_NOW"),
    cancelButton: t("common:CANCEL"),
  };

  // The recorded namespace is the only authority on whether something is deployed: absent means
  // never deployed, or already deleted. The latest build survives deletion, so it cannot be used here.
  const hasLiveDeployment = Boolean(repoDetails?.data?.repo?.deployedNamespace);

  const deploymentUrl =
    latestBuild?.defaultDeploymentUrl ||
    repoDetails?.data?.repo?.defaultDeploymentUrl ||
    "";

  // The latest build is what is live; before the first build, the repository's own setting.
  const domainTarget = latestBuild ?? repoDetails?.data?.repo;
  const customDomainOnly = isCustomDomainOnly(domainTarget);
  const liveDeploymentUrl = customDomainOnly
    ? domainTarget?.customDeploymentUrl || ""
    : deploymentUrl;

  const repoDisplayName =
    latestBuild?.repoName.split("/").pop() || latestBuild?.repoName;

  const handleSettingsClick = (e: React.MouseEvent) => {
    e.stopPropagation();
    handleSettings(latestBuild?.itemId || "", repoId);
  };

  const handleSettings = (_buildId: string, _repoId: string) => {
    setIsSettingsModalOpen(true);
  };

  const handleCloseModal = () => {
    setIsSettingsModalOpen(false);
    setIsDeploymentSettingsForDeploy(false);
  };

  const isProcessing = isDeploying || isInitialDeploying;

  if (!repoId || !projectKey) {
    return (
      <div className="flex h-screen items-center justify-center">
        <div className="text-center">
          <div className="mb-4 text-lg text-red-600">
            {t("REPO_DETAILS.MISSING_PARAMETERS")}
          </div>
          <div className="mb-4 text-sm text-low-emphasis">
            {/* eslint-disable-line no-restricted-syntax -- URL parameter names, shown as code identifiers */}
            repoId: {repoId || "MISSING"}
            <br />
            {/* eslint-disable-line no-restricted-syntax -- URL parameter names, shown as code identifiers */}
            projectKey: {projectKey || "MISSING"}
          </div>
          <div className="space-x-2">
            <button
              onClick={() => navigate(-1)}
              className="rounded bg-gray-500 px-4 py-2 text-white">
              {t("REPO_DETAILS.GO_BACK")}
            </button>
          </div>
        </div>
      </div>
    );
  }
  if (isLoading) {
    return <LoadingSpinner variant="overlay" label={t("common:LOADING")} />;
  }

  if (
    repoDetails?.data?.build.length === 0 &&
    repoDetails?.data?.repo !== null
  ) {
    const preDeployTab = preDeployTabFor(tabId);

    return (
      <div className="mx-auto pb-8">
        <div className="mt-2 space-y-2">
          <div className="flex items-center gap-2">
            <BackIconButton onClick={handleGoBack} data-testid="back-button" />
            <div>
              <h1 className="text-2xl font-semibold">{t("REPO_DETAILS.REPOSITORY_DETAILS")}</h1>
              <div className="text-sm text-muted-foreground">
                {repoDetails?.data?.repo.repoName || ""}
              </div>
            </div>
          </div>

          {/* Environment variables are deliberately reachable before the first deployment: the
              server keys them on the repository alone, and the first pipeline run reads whatever
              is stored at that point. Without this the set could only be created after a
              deployment that already needed it. */}
          <Tabs value={preDeployTab} onValueChange={setTabId}>
            <div className="mb-5 mt-6 flex items-center justify-between rounded text-base">
              <div className="md:hidden">
                <Select value={preDeployTab} onValueChange={setTabId}>
                  <SelectTrigger className="w-52">
                    <SelectValue />
                  </SelectTrigger>
                  <SelectContent>
                    <SelectItem value="details">{t(REPO_DETAILS_TAB_DETAILS)}</SelectItem>
                    <SelectItem value="secrets">
                      {t(REPO_DETAILS_TAB_ENVIRONMENT_VARIABLES)}
                    </SelectItem>
                  </SelectContent>
                </Select>
              </div>
              <div className="hidden md:block">
                <TabsList>
                  <TabsTrigger value="details" className="w-20">
                    {t(REPO_DETAILS_TAB_DETAILS)}
                  </TabsTrigger>
                  <TabsTrigger value="secrets" className="px-4">
                    {t(REPO_DETAILS_TAB_ENVIRONMENT_VARIABLES)}
                  </TabsTrigger>
                </TabsList>
              </div>
            </div>

            <TabsContent value="details">
              <Card>
                <div className="flex h-auto flex-col items-center justify-center self-stretch rounded-sm bg-background px-1 py-5">
                  <div className="mx-auto flex h-16 w-16 items-center justify-center rounded-full bg-secondary">
                    <GitBranch className="h-8 w-8 text-low-emphasis" />
                  </div>
                  <div className="flex flex-col items-center gap-2">
                    <h3 className="py-4 text-xl font-semibold text-high-emphasis">
                      {t("REPO_DETAILS.NO_DEPLOYMENTS")}
                    </h3>

                    <p className="max-w-md items-center text-center text-sm text-low-emphasis">
                      {t("REPO_DETAILS.NOT_DEPLOYED_YET")}
                    </p>
                  </div>
                  <Button
                    onClick={handleDeploy}
                    disabled={isProcessing}
                    className="mt-4">
                    {t("REPO_DETAILS.DEPLOY_NOW")}
                  </Button>
                </div>
                <DeploymentSettingsModal
                  isOpen={isSettingsModalOpen}
                  onClose={handleCloseModal}
                  repoId={repoId}
                  isDeploymentFlow={isDeploymentSettingsForDeploy}
                  onDeploy={handleDeployFromSettings}
                  isDeploying={isDeploying}
                  pageNumber={buildPageNumber}
                  pageSize={buildPageSize}
                />
              </Card>
            </TabsContent>

            <TabsContent value="secrets">
              <SecretsTab
                repoId={repoId}
                repoName={repoDetails?.data?.repo.repoName}
              />
            </TabsContent>
          </Tabs>
        </div>
      </div>
    );
  }
  const tabChangedHandler = (value: keyof typeof REPO_DETAILS_PROVIDERS) => {
    setTabId(value);
  };
  // The Pagination control is 0-based; the API is 1-based.
  const handleHistoryPageChange = (pageIndex: number) => {
    setHistoryPageNumber(pageIndex + 1);
  };

  return (
    <div className="mx-auto pb-8">
      <div className="mt-2 space-y-2">
        <div className="mb-4 flex flex-col gap-3 sm:mb-6 sm:flex-row sm:items-center sm:justify-between">
          <div className="flex items-center gap-2">
            <BackIconButton
              onClick={handleGoBack}
              data-testid="back-button"
            />
            <div>
              <h1 className="text-lg font-semibold sm:text-2xl">
                {latestBuild?.repoName.split("/").pop() ||
                  latestBuild?.repoName}
              </h1>
            </div>
          </div>

          <div className="flex items-center gap-2 sm:gap-4">
            {/* Hidden until tracing and logs are available for repositories. */}
            {/* <Button variant="outline" disabled>
              <div className="flex h-8 w-8 items-center justify-center">
                <ChartGantt size={20} />
              </div>
              <span className="hidden sm:inline">Tracing</span>
            </Button>
            <Button variant="outline" disabled>
              <div className="flex h-8 w-8 items-center justify-center">
                <Logs size={20} />
              </div>
              <span className="hidden sm:inline">Logs</span>
            </Button> */}

            <Button variant="outline" onClick={handleSettingsClick}>
              <div className="flex h-8 w-8 items-center justify-center">
                <Settings size={20} />
              </div>
              <span className="hidden sm:inline">
                {t("REPO_DETAILS.CONFIGURE")}
              </span>
            </Button>
          </div>
        </div>
        <Tabs
          value={tabId}
          onValueChange={(value: string) =>
            tabChangedHandler(value as keyof typeof REPO_DETAILS_PROVIDERS)
          }>
          <div className="mb-5 mt-6 flex items-center justify-between rounded text-base">
            <div className="md:hidden">
              <Select
                value={tabId}
                onValueChange={(value: string) =>
                  tabChangedHandler(
                    value as keyof typeof REPO_DETAILS_PROVIDERS,
                  )
                }>
                <SelectTrigger className="w-52">
                  <SelectValue />
                </SelectTrigger>
                <SelectContent>
                  <SelectItem value="details">{t(REPO_DETAILS_TAB_DETAILS)}</SelectItem>
                  <SelectItem value="history">{t("REPO_DETAILS.TAB_HISTORY")}</SelectItem>
                  <SelectItem value="secrets">
                    {t(REPO_DETAILS_TAB_ENVIRONMENT_VARIABLES)}
                  </SelectItem>
                </SelectContent>
              </Select>
            </div>
            <div className="hidden md:block">
              <TabsList>
                <TabsTrigger value="details" className="w-20">
                  {t(REPO_DETAILS_TAB_DETAILS)}
                </TabsTrigger>
                <TabsTrigger value="history" className="w-20">
                  {t("REPO_DETAILS.TAB_HISTORY")}
                </TabsTrigger>
                <TabsTrigger value="secrets" className="px-4">
                  {t(REPO_DETAILS_TAB_ENVIRONMENT_VARIABLES)}
                </TabsTrigger>
              </TabsList>
            </div>
          </div>
          <TabsContent value="details">
            <div className="flex flex-col gap-5">
              <Card>
                <CardHeader className="flex w-full flex-col gap-3 sm:flex-row sm:items-center sm:justify-between">
                  {" "}
                  <h3 className="text-lg font-semibold">
                    {t("REPO_DETAILS.DEPLOYMENT_INFORMATION")}
                  </h3>
                  <div className="flex w-full flex-col gap-2 sm:w-auto sm:flex-row sm:items-center">
                    <Dialog
                      open={isModalOpen}
                      onOpenChange={(open) =>
                        open ? openDeploy() : setIsModalOpen(false)
                      }>
                      <DialogTrigger asChild>
                        <Button
                          variant="outline"
                          disabled={isDeploying || isDeleting}
                          className="w-full shadow-xs sm:w-auto">
                          <div className="flex items-center justify-center gap-2">
                            <Rocket size={20} />
                            <span>
                              {isDeploying
                                ? t("REPO_DETAILS.DEPLOYING")
                                : t("REPO_DETAILS.DEPLOY")}
                            </span>
                          </div>
                        </Button>
                      </DialogTrigger>
                      <ConfirmationModal
                        data={confirmationData}
                        onCancel={handleCancel}
                        onConfirm={handleManualDeploy}
                        buttonState={{
                          confirm: { disable: isDeploying },
                        }}
                      />
                    </Dialog>

                    <DeleteDeploymentButton
                      hasLiveDeployment={hasLiveDeployment}
                      repoName={repoDisplayName}
                      deploymentUrl={liveDeploymentUrl}
                      isDeleting={isDeleting}
                      isDisabled={isDeploying}
                      isModalOpen={isDeleteModalOpen}
                      onModalOpenChange={setIsDeleteModalOpen}
                      onConfirm={handleDeleteDeployment}
                      onCancel={handleDeleteCancel}
                    />
                  </div>
                </CardHeader>
                <CardContent>
                  {" "}
                  <div className="my-2 grid w-full grid-cols-1 gap-4 md:grid-cols-2 md:gap-6">
                    <div className="space-y-4">
                      <div className="space-y-2">
                        <p className="text-sm text-low-emphasis">{t("REPO_DETAILS.REPO_URL")}</p>
                        <a
                          href={latestBuild?.repoUrl || "#"}
                          target="_blank"
                          rel="noopener noreferrer"
                          className="block truncate text-sm text-primary hover:underline"
                          onClick={(e) => e.stopPropagation()}>
                          {latestBuild?.repoUrl || t(REPO_DETAILS_NOT_AVAILABLE)}
                        </a>
                      </div>

                      <div className="space-y-2">
                        <p className="text-sm text-low-emphasis">
                          {t("REPO_DETAILS.DEPLOYS_TO")}
                        </p>
                        {customDomainOnly ? (
                          <CustomDomainOnlyTarget url={deploymentUrl} />
                        ) : (
                          <DeploymentTargetLink
                            isLive={hasLiveDeployment}
                            url={deploymentUrl}
                          />
                        )}
                      </div>

                      <div className="space-y-2">
                        <p className="text-sm text-low-emphasis">
                          {t("REPO_DETAILS.CUSTOM_DEPLOYMENT_URL")}
                        </p>
                        <CustomDomainList
                          target={repoDetails?.data?.repo}
                          emptyText={t(REPO_DETAILS_NOT_AVAILABLE)}
                          linkClassName="text-primary"
                        />
                      </div>
                    </div>

                    <div className="grid grid-cols-1 gap-4 md:mb-4 md:gap-6">
                      <div className="space-y-4">
                        <div className="space-y-2" data-testid="deployment-status">
                          <p className="text-sm text-low-emphasis">
                            {t("REPO_DETAILS.DEPLOYMENT_STATUS")}
                          </p>
                          <DeploymentStatusIndicator
                            hasLiveDeployment={hasLiveDeployment}
                            latestBuild={latestBuild}
                            buildStatus={latestBuild?.status}
                            repoStatus={
                              repoDetails?.data?.repo?.lastDeploymentStatus
                            }
                          />
                        </div>

                        <div className="space-y-2">
                          <p className="text-sm text-low-emphasis">
                            {t("REPO_DETAILS.LATEST_DEPLOYMENT_DATE")}
                          </p>
                          <span className="text-sm">
                            {latestBuild
                              ? formatFullDate(
                                  new Date(
                                    repoDetails?.data?.repo
                                      ?.lastDeploymentDate as string,
                                  ),
                                )
                              : t(REPO_DETAILS_NOT_AVAILABLE)}
                          </span>
                        </div>

                        <div className="space-y-2">
                          <p className="text-sm text-low-emphasis">
                            {t("REPO_DETAILS.DEPLOYMENT_TYPE")}
                          </p>
                          <span className="text-sm">
                            {(() => {
                              const result =
                                DEPLOYMENT_OPTIONS_DETAILS.find(
                                  (option) =>
                                    option.value.toLowerCase() ===
                                    repoDetails?.data.repo.deploymentType?.toLowerCase(),
                                )?.label || t(REPO_DETAILS_NOT_AVAILABLE);
                              return result;
                            })()}
                          </span>
                        </div>

                        {deployTarget && (
                          <div className="space-y-2">
                            <p className="text-sm text-low-emphasis">
                              {t("REPO_DETAILS.DEPLOYS_AS")}
                            </p>
                            <span className="text-sm">
                              {
                                DEPLOY_TARGET_OPTIONS.find(
                                  (option) =>
                                    option.value === deployTarget.target,
                                )?.label
                              }
                            </span>
                          </div>
                        )}
                      </div>
                    </div>
                  </div>
                  <div className="w-full">
                    <Separator
                      orientation="horizontal"
                      className="my-2 w-full"
                    />

                    <div className="flex w-full flex-col gap-3 pb-2 pt-4 sm:flex-row sm:items-center sm:justify-between">
                      <h3 className="text-lg font-semibold">
                        {t("REPO_DETAILS.DEPLOYMENT_HISTORY")}
                      </h3>
                    </div>
                    <DeploymentObservability
                      builds={filteredBuilds}
                      viewLatestBuild={true}
                      dataUpdatedAt={dataUpdatedAt}
                    />
                  </div>
                </CardContent>
              </Card>
              <Alert
                repoId={repoId}
                status={latestBuild?.status || ""}
                latestBuild={latestBuild}
                buildLength={filteredBuilds?.length}
              />
            </div>
          </TabsContent>
          <TabsContent value="history">
            <Card>
              <div className="flex w-full flex-col gap-3 pb-2 pt-4 sm:flex-row sm:items-center sm:justify-between">
                <div className="flex flex-col items-start gap-2">
                  <h3 className="text-lg font-semibold">
                    {t("REPO_DETAILS.DEPLOYMENT_HISTORY")}
                  </h3>
                </div>
              </div>
              <DeploymentObservability
                builds={filteredBuilds}
                startIndex={
                  (historyPageNumber - 1) * HISTORY_BUILD_PAGE_SIZE + 1
                }
                totalCount={totalBuildCount}
                dataUpdatedAt={dataUpdatedAt}
              />
              {totalBuildCount > HISTORY_BUILD_PAGE_SIZE && (
                <div className="mt-4 flex items-center px-4 pb-4 md:justify-end">
                  <Pagination
                    page={historyPageNumber - 1}
                    pageSize={HISTORY_BUILD_PAGE_SIZE}
                    onChange={handleHistoryPageChange}
                    totalCount={totalBuildCount}
                  />
                </div>
              )}
            </Card>
          </TabsContent>
          <TabsContent value="secrets">
            <SecretsTab
              repoId={repoId}
              repoName={repoDetails?.data?.repo.repoName}
            />
          </TabsContent>
        </Tabs>
      </div>

      <DeploymentSettingsModal
        isOpen={isSettingsModalOpen}
        onClose={handleCloseModal}
        repoId={repoId}
        isDeploymentFlow={isDeploymentSettingsForDeploy}
        onDeploy={handleDeployFromSettings}
        isDeploying={isDeploying}
        pageNumber={buildPageNumber}
        pageSize={buildPageSize}
      />
    </div>
  );
}
