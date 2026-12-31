import { IProject } from "@blocks-deployment/components/deployment-home/deployment-overview";
import type { IRepoResponse } from "@blocks-deployment/components/deployment-home/repo-cards/repo-cards";
import { IProvider, IRegion } from "./deployment-settings";
import { DeploymentFormData } from "./github-info";
import { IDeploymentLogsDenormalizedPayload } from "./live-logs";
import type { IDeploymentWarning } from "./webhook-messages";

export interface IBuild {
  id: string;
  blocksUserId: string;
  repoId: string;
  commit: string | null;
  branch: string;
  imageName: string;
  status: string;
  eventName: string;
  duration: number;
  createdAt: string;
  lastUpdatedAt: string;
  buildImageName: string | null;
  pipelineRunName: string;
  html_url: string | null;
  events: IDeploymentLogsDenormalizedPayload[];
  repoName: string;
  repoUrl: string;
}

interface MachineSpec {
  id: string;
  ram: string;
  cpu: string;
  bandwidth: string;
  status: string;
}

interface DeploySettings {
  hostingProvider: IProvider;
  region: IRegion;
  machineConfig: MachineSpec;
  deploymentType: string;
}

export interface CardRepoAndBranchesResponse {
  builds: IBuild[];
  id: string;
  blocksUserId: string;
  projectId: string;
  projectName: string | null;
  name: string;
  url: string | null;
  deploymentUrl: string;
  branch: string | null;
  commit: string | null;
  createDate: string;
  lastUpdateDate: string;
  deploySettings: DeploySettings;
}

export interface IChangeSettings {
  deploymentType: "auto" | "manual";
  hostingProviderId: string;
  machineConfigId: string;
  regionId: string;
  repoId: string;
}

export interface IUpdateRepoSettingsPayload {
  repoId: string;
  lastDeploymentStatus: string;
  projectEnv?: string;
  projectName?: string;
  deploymentType?: "auto" | "manual";
  hostingProviderId?: string;
  machineConfigId?: string;
  regionId?: string;
  /** Left out, the stored value is kept. */
  isCustomDomainOnly?: boolean;
}
export interface IChangeRepoSpecs {
  repoId: string;
  projectEnv?: string;
  projectName?: string;
  deploymentType?: "auto" | "manual";
  hostingProviderId?: string;
  machineConfigId?: string;
  regionId?: string;
  viewInBlocksMonitor?: boolean;
  /** Left out, the stored choice is used. */
  deployTarget?: "blob" | "k8s";
}

/** What the deploy endpoints return once a build has been queued. */
export interface IDeploymentStartResponse {
  buildId?: string;
  /** Set when the deploy went through but the opted-in Blocks Monitor could not be created. */
  monitorError?: string;
  /** Set when the deploy went through but the GitHub webhook is not in the state its mode asks for. */
  warning?: IDeploymentWarning;
}

/** What a Settings save (repo-settings-update) answers with. */
export interface IRepoSettingsUpdateResponse {
  isSuccess?: boolean;
  message?: string;
  /** Set when the settings were saved but the GitHub webhook is not in the state their mode asks for. */
  warning?: IDeploymentWarning;
}

/** repos-list response: the project's repositories. */
export interface IReposListResponse {
  data?: IRepoResponse[];
}

export interface IAllProjectsResponse {
  data: IProject[];
  isLoading: boolean;
  isError: boolean;
  error: unknown;
  refetch: () => void;
}

export interface IDeploymentSettingsProps {
  selectedRepo: string | null;
  selectedBranch: string | null;
  specsData: IProvider[] | undefined;
  deploymentData: DeploymentFormData;
  onDeploymentDataChange: (data: DeploymentFormData) => void;
}

export interface IProviderDestination {
  destination: string;
}
export interface IManualDeploymentPayload {
  repoId: string;
}
