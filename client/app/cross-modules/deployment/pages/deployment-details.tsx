import { PageHeader } from "@/components/page-header/page-header";
/* eslint-disable @typescript-eslint/no-explicit-any */
import React, { useCallback, useEffect, useMemo, useState } from "react";
import { useT } from "@seliseblocks/genesis-os";
import { useParams, useNavigate, useSearchParams } from "react-router";
import { Button } from "@/components/ui-kits/button/button";
import { useGetCardProjectAndBranch } from "@/cross-modules/deployment/hooks/use-github-info";
import { toast } from "@/hooks/use-toast";
import DeploymentSettingsModal from "@blocks-deployment/components/deployment-details/deployment-settings-modal/deployment-settings-modal";
import { ChevronLeft } from "lucide-react";
import DeploymentLogsTab from "@blocks-deployment/components/deployment-details/tabs/deployment-logs-tab";
import SASTTab from "@blocks-deployment/components/deployment-details/tabs/sast-tab";
import SCATab from "@blocks-deployment/components/deployment-details/tabs/sca-tab";
import { DeploymentEventGroup, DeploymentEventType } from "@blocks-deployment/models/live-logs";
import ComingSoonTab from "@blocks-deployment/components/deployment-details/tabs/coming-soon";
import { IHttpError } from "@blocks-deployment/models/github-info";
import { useScopedPath } from "@/hooks/use-scoped-path";

export interface IDeploymentEvent {
  id: string;
  buildId: string;
  eventType: DeploymentEventType;
  message: string;
  eventGroup: DeploymentEventGroup;
  createdAt: string;
  lastUpdateDate?: string;
}

export interface IDeploymentPageData {
  blocksUserId: string;
  repoId: string;
  repoName: string;
  repoUrl: string;
  defaultDeploymentUrl: string;
  customDeploymentUrl: string | null;
  /** The repository's setting when this build started. Absent on older builds, which deployed to both. */
  isCustomDomainOnly?: boolean;
  commit: string | null;
  branch: string;
  imageName: string;
  status: string;
  eventName: string;
  duration: number;
  buildImageName: string | null;
  pipelineRunName: string;
  html_url: string | null;
  events: IDeploymentEvent[];
  itemId: string;
  createdDate: string;
  lastUpdatedDate: string;
  createdBy: string;
  language: string | null;
  lastUpdatedBy: string | null;
  organizationIds: string[];
  tags: string[];
  deploymentType?: string | null;
}

export interface IDeploymentResponse {
  data: IDeploymentPageData;
  message: string | null;
  statusCode: number;
  errors: any;
  isSuccess: boolean;
}

const DeploymentDetails = () => {
  const { t } = useT("release.deployment.pages");
  const navigate = useNavigate();
  const scoped = useScopedPath();
  // A string, unlike the function useScopedPath returns, is stable across renders.
  const deploymentPath = scoped("deployment");
  const { buildId } = useParams();
  const [searchParams] = useSearchParams();
  const tabFromUrl = searchParams.get("tab");

  const buildIdStr = useMemo(() => {
    return Array.isArray(buildId) ? buildId[0] : buildId;
  }, [buildId]);

  const [activeTab, setActiveTab] = useState(() => tabFromUrl || "deployment-logs");
  // A ?tab= in the URL selects that tab, including when it changes later.
  const [syncedTabFromUrl, setSyncedTabFromUrl] = useState(tabFromUrl);
  if (syncedTabFromUrl !== tabFromUrl) {
    setSyncedTabFromUrl(tabFromUrl);
    if (tabFromUrl) {
      setActiveTab(tabFromUrl);
    }
  }
  const [isSettingsModalOpen, setIsSettingsModalOpen] = useState(false);

  const queryResult = useGetCardProjectAndBranch(buildIdStr ?? "");
  const { data: apiResponse, isSuccess, isError, error, isLoading, refetch } = queryResult;

  const cardData = (apiResponse as IDeploymentResponse | undefined)?.data;

  useEffect(() => {
    if (isError && error && typeof error === "object" && "errors" in error) {
      const httpError = error as IHttpError;
      const errorResponse = httpError.errors;

      if (errorResponse.data === null && errorResponse.isSuccess === false) {
        navigate(deploymentPath);
      }
    }
  }, [isError, error, navigate, deploymentPath]);

  useEffect(() => {
    if (buildIdStr && buildIdStr.trim() !== "") {
      refetch();
    }
  }, [buildIdStr, refetch]);

  const handleCloseModal = useCallback(() => {
    setIsSettingsModalOpen(false);
  }, []);

  const handleGoBack = () => {
    navigate(-1);
  };

  const tabs = useMemo(
    () => [
      {
        id: "deployment-logs",
        label: t("DEPLOYMENT_DETAILS.TAB_DEPLOYMENT_LOGS"),
        component: DeploymentLogsTab,
      },
      {
        id: "sast",
        label: "SAST",
        component: SASTTab,
      },
      {
        id: "sca",
        label: "SCA",
        component: SCATab,
      },
      {
        id: "dast",
        label: "DAST",
        component: ComingSoonTab,
      },
    ],
    [t],
  );

  React.useEffect(() => {
    if (isError) {
      toast({
        variant: "destructive",
        title: t("common:ERROR"),
        description: t("DEPLOYMENT_DETAILS.FETCH_FAILED"),
      });
    }
  }, [isError, t]);

  if (!buildIdStr) {
    return (
      <div className="flex h-64 w-full items-center justify-center">
        <div className="text-center">
          <div className="mb-2 h-8 w-8 animate-spin rounded-full border-4 border-gray-300 border-t-blue-600"></div>
          <p className="text-sm text-gray-600">{t("DEPLOYMENT_DETAILS.LOADING")}</p>
        </div>
      </div>
    );
  }

  const activeTabData = tabs.find((tab) => tab.id === activeTab);
  const ActiveTabComponent = activeTabData?.component;

  return (
    <>
      <div className="mb-8 mt-5 flex h-full w-full flex-col items-center gap-4">
        <div className="flex w-full flex-col items-start gap-4">
          <div className="flex w-full items-center justify-between">
            <div className="flex items-center gap-2">
              <Button variant={"ghost"} onClick={handleGoBack} className="pl-0">
                <ChevronLeft size={20} />
              </Button>
              <PageHeader
                className="mb-0 sm:mb-0"
                title={buildIdStr ?? ""}
                description={t("DEPLOYMENT_DETAILS.DESCRIPTION")}
              />
            </div>
          </div>

          <div className="w-fit">
            <nav
              className="frost-tabs flex max-w-full overflow-x-auto"
              aria-label={t("DEPLOYMENT_DETAILS.TABS_LABEL")}
            >
              {tabs.map((tab) => (
                <button
                  key={tab.id}
                  onClick={() => setActiveTab(tab.id)}
                  aria-pressed={activeTab === tab.id}
                  data-state={activeTab === tab.id ? "active" : "inactive"}
                  className="frost-tab shrink-0 whitespace-nowrap text-sm font-medium focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-ring"
                >
                  {tab.label}
                </button>
              ))}
            </nav>
          </div>

          <div className="w-full">
            {ActiveTabComponent && (
              <ActiveTabComponent
                buildId={buildIdStr}
                cardData={cardData}
                isLoading={isLoading}
                isError={isError}
                isSuccess={isSuccess}
              />
            )}
          </div>
        </div>
      </div>

      <DeploymentSettingsModal
        isOpen={isSettingsModalOpen}
        onClose={handleCloseModal}
        repoId={(cardData as any)?.repoId || ""}
      />
    </>
  );
};

export default DeploymentDetails;
