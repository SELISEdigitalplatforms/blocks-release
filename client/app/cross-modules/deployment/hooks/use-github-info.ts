import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import { githubInfoService } from "../services/github-info.service";
import { IBuildApiResponse } from "@blocks-deployment/models/deployed-logs";
import type {
  IChangeRepoSpecs,
  IChangeSettings,
  IManualDeploymentPayload,
  IRepoSettingsUpdateResponse,
  IUpdateRepoSettingsPayload,
} from "@blocks-deployment/models/utils";
import { isLiveBuildStatus } from "@blocks-deployment/utils/deployment-logs.utils";

/**
 * How often a repository whose newest build is still going is re-read.
 *
 * Nothing pushes the build record's own fields at the page - the status badge is kept
 * live by notifications, but the timestamps behind the elapsed time, the repo's
 * deployment date and its deployment URL only change when the record is fetched again.
 * Ten seconds keeps those close enough to the badge without polling a build that is
 * usually minutes long once a second.
 */
const LIVE_BUILD_POLL_INTERVAL_MS = 10_000;

/** Only the part of the repo-details response the poll has to look at. */
type RepoDetailsPollData = {
  data?: { build?: { status?: string; createdDate?: string }[] };
};

/**
 * Whether the newest build in a response is still going.
 *
 * The newest build only - not `some` - because a build abandoned mid-run keeps whatever
 * status it had, and polling on any live-looking row would leave the page refetching
 * forever over a record that will never change again.
 */
const hasLiveBuild = (data: RepoDetailsPollData | undefined): boolean => {
  const builds = data?.data?.build;
  if (!Array.isArray(builds) || builds.length === 0) return false;

  // Seeded with the first build rather than relying on reduce's no-initial-value form,
  // which throws on an empty array. The length guard above already rules that out, but
  // the seed makes the function safe to read on its own.
  const newest = builds.reduce(
    (latest, current) =>
      new Date(current?.createdDate ?? 0) > new Date(latest?.createdDate ?? 0)
        ? current
        : latest,
    builds[0],
  );

  return isLiveBuildStatus(newest?.status);
};

export const useGithubVerification = (code: string) => {
  return useQuery({
    queryKey: ["github-verification", code],
    queryFn: () => githubInfoService.verifyAuthorization(code),
  });
};
export const useValidateAuthorization = () => {
  return useQuery({
    queryKey: ["verify-auth"],
    queryFn: () => githubInfoService.checkAlreadyAuthorization(),
    retry: false,
  });
};

export const useRevokeAccess = () => {
  return useQuery({
    queryKey: ["revoke-access"],
    queryFn: () => githubInfoService.revokeAccess(),
    retry: false,
  });
};

export const useGetGithubRepos = (
  isVerificationSuccessful: boolean,
  search?: string,
  page?: number,
  perPage?: number,
) => {
  return useQuery({
    queryKey: ["github-repos", isVerificationSuccessful, search, page, perPage],
    queryFn: () => githubInfoService.getGithubRepos(search, page, perPage),
    enabled: isVerificationSuccessful,
    retry: false,
    staleTime: 0, // Always fetch fresh data
    refetchOnMount: true,
    refetchOnWindowFocus: false,
  });
};

export const useGetRepositoryUser = (isVerificationSuccessful: boolean) => {
  return useQuery({
    queryKey: ["repository-user", isVerificationSuccessful],
    queryFn: () => githubInfoService.getRepositoryUser(),
    enabled: isVerificationSuccessful,
    retry: false,
    staleTime: 5 * 60 * 1000,
  });
};

export const useRemoveAuthorization = () => {
  const queryClient = useQueryClient();

  return useMutation({
    mutationKey: ["remove-authorization"],
    mutationFn: githubInfoService.removeAuthorization,
    onSuccess: () => {
      queryClient.setQueryData(["verify-auth"], () => undefined);
      queryClient.setQueryData(["github-repos"], () => []);
      queryClient.setQueryData(["repository-user"], () => undefined);
    },
  });
};

export const useGithubBranches = (repo: string) => {
  return useQuery({
    queryKey: ["github-branches", repo],
    queryFn: () => githubInfoService.getGithubBranches(repo),
    enabled: !!repo,
    retry: false,
    staleTime: 5 * 60 * 1000,
  });
};

export const useRepoAndGitBranchMatch = (
  repoId: string,
  enabled: boolean = true,
) => {
  return useQuery({
    queryKey: ["git-branch-match", repoId],
    queryFn: () => githubInfoService.getRepoAndGitBranchMatch(repoId),
    enabled: !!repoId && enabled,
    retry: false,
    refetchOnMount: true,
  });
};

export const useGetAllProjects = (
  options?: {
    refetchOnMount: boolean;
    refetchOnWindowFocus: boolean;
    forceRefresh?: boolean;
  },
  projectKey: string = "",
) => {
  return useQuery({
    // repos-list is scoped to the currently-impersonated tenant, so isolate the
    // cache per project. Switching projects yields a query with no data for the new
    // key -> isPending is true -> the loader shows instead of the previous project's list.
    queryKey: ["projects", projectKey],
    queryFn: () => githubInfoService.getAllProjects(),
    retry: false,
    staleTime: options?.forceRefresh ? 0 : 5 * 60 * 1000,
    refetchOnMount: options?.refetchOnMount ? "always" : true,
    refetchOnWindowFocus: options?.refetchOnWindowFocus ?? false,
  });
};

export const useGetAllRepoBuilds = (
  projectId: string,
  options?: {
    refetchOnMount: boolean;
    refetchOnWindowFocus: boolean;
    forceRefresh?: boolean;
  },
) => {
  return useQuery({
    queryKey: ["repo-builds", projectId],
    queryFn: () => {
      if (!projectId) {
        throw new Error("Project ID is required");
      }
      return githubInfoService.getAllRepoBuilds();
    },
    enabled: !!projectId,
    retry: false,
    staleTime: options?.forceRefresh ? 0 : 5 * 60 * 1000,
    refetchOnMount: options?.refetchOnMount ? "always" : true,
    refetchOnWindowFocus: options?.refetchOnWindowFocus ?? false,
  });
};

export const useGetRepoDetails = (
  repoId: string,
  options?: {
    refetchOnMount?: boolean;
    refetchOnWindowFocus?: boolean;
    forceRefresh?: boolean;
    branch?: string;
    pageNumber?: number;
    pageSize?: number;
    /**
     * Keep re-reading the repo while its newest build is still running, and stop once it
     * lands. Opt-in, so callers that only need the record once - the settings modal, which
     * stays mounted while closed - are not put on a timer.
     */
    pollWhileBuilding?: boolean;
  },
) => {
  const { branch, pageNumber, pageSize } = options ?? {};

  return useQuery({
    // repoId stays in second position so ["repo-details", repoId] remains a prefix of
    // this key and existing invalidateQueries calls keep matching it.
    queryKey: ["repo-details", repoId, branch, pageNumber, pageSize],
    queryFn: () => {
      if (!repoId) {
        throw new Error("Repo ID is required");
      }
      // Only pass params when the caller actually asked for some, so callers that do
      // not paginate keep the exact single-argument call they had before.
      const hasParams =
        branch !== undefined || pageNumber !== undefined || pageSize !== undefined;

      return hasParams
        ? githubInfoService.getRepoDetails(repoId, { branch, pageNumber, pageSize })
        : githubInfoService.getRepoDetails(repoId);
    },
    enabled: !!repoId,
    staleTime: options?.forceRefresh ? 0 : 5 * 60 * 1000,
    refetchOnMount: options?.refetchOnMount ? "always" : true,
    refetchOnWindowFocus: options?.refetchOnWindowFocus ?? false,
    // Read off the query's own data rather than a value computed in the caller, so the
    // polling stops on the response that reports the build finished instead of a render
    // later. `refetchIntervalInBackground` is left off: a hidden tab need not poll.
    refetchInterval: options?.pollWhileBuilding
      ? (query) =>
          hasLiveBuild(query.state.data as RepoDetailsPollData | undefined)
            ? LIVE_BUILD_POLL_INTERVAL_MS
            : false
      : false,
    retry: false,
  });
};

export const useInitialRepoDeployment = () => {
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: (payload: IChangeRepoSpecs) =>
      githubInfoService.repoInitialDeploy(payload),
    onSuccess: (data) => {
      queryClient.setQueryData(["repo-id"], data);
      queryClient.invalidateQueries({ queryKey: ["repo-details"] });
    },
    onError: (error) => {
      console.error("Repo initial deployment failed:", error);
    },
  });
};

export const useDeleteDeployment = () => {
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: (repoId: string) => githubInfoService.deleteDeployment(repoId),
    onSuccess: (_data, repoId) => {
      // Refetch so the page reflects the cleared deployment rather than the stale live one.
      void queryClient.invalidateQueries({ queryKey: ["repo-details", repoId] });
    },
    onError: (error) => {
      console.error("Delete deployment failed:", error);
    },
  });
};

export const useManualDeployment = () => {
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: (options: IManualDeploymentPayload) =>
      githubInfoService.manualDeploy(options),
    onSuccess: (data) => {
      queryClient.setQueryData(["repo-id"], data);

      queryClient.invalidateQueries({ queryKey: ["github-repos"] });
    },
    onError: (error) => {
      console.error("Manual Clone failed:", error);
    },
  });
};
export const useGetSpecs = () => {
  return useQuery({
    queryKey: ["specs"],
    queryFn: () => githubInfoService.getSpecs(), // or whatever service contains getSpecs
    // enabled: isVerificationSuccessful,
    retry: false,
    staleTime: 5 * 60 * 1000,
  });
};

export const useGetCardProjectAndBranch = (buildId: string) => {
  return useQuery<IBuildApiResponse>({
    queryKey: ["project-repo", buildId],
    queryFn: () => {
      if (!buildId) {
        throw new Error("Build ID is required");
      }
      return githubInfoService.getCardRepoAndBranches(buildId);
    },
    enabled: !!buildId,
    retry: false,
    staleTime: 5 * 60 * 1000,
  });
};

export const useChangeBuildSpecs = () => {
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: (payload: IChangeSettings) =>
      githubInfoService.changeBuildSpecs(payload),
    onSuccess: (data) => {
      queryClient.setQueryData(["build-specs"], data);

      queryClient.invalidateQueries({ queryKey: ["repo-specs"] });
      queryClient.invalidateQueries({ queryKey: ["repo-builds"] });
    },
    onError: (error) => {
      console.error("Build specs change failed:", error);
    },
  });
};

export const useUpdateRepoSettings = ({
  onSuccess,
  onError,
}: {
  /** Receives the response, which may carry a `warning`. */
  onSuccess?: (response: IRepoSettingsUpdateResponse) => void;
  /** Receives the error, whose `errors.webhook` names a refused switch to Git based deployment. */
  onError?: (error: unknown) => void;
}) => {
  const queryClient = useQueryClient();

  return useMutation({
    mutationFn: (payload: IUpdateRepoSettingsPayload) =>
      githubInfoService.updateRepoSettings(payload),
    onSuccess: (data) => {
      queryClient.setQueryData(["repo-specs"], data);
      queryClient.invalidateQueries({ queryKey: ["repo-builds"] });
      queryClient.invalidateQueries({ queryKey: ["repo-details"] });
      onSuccess?.(data);
    },
    onError: (error) => {
      onError?.(error);
    },
  });
};
