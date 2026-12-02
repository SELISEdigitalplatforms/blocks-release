import React, { useEffect, useRef, useState } from "react";
import { DeploymentHistory, useT } from "@seliseblocks/genesis-os";
import { useNavigate } from "react-router";
import {
  getBuildDurationLabel,
  isLiveBuildStatus,
} from "@blocks-deployment/utils/deployment-logs.utils";
import { IPipeline } from "@blocks-deployment/pages/repo-details";
import { DeploymentStatusBadge, useDeploymentStatus } from "./notification-listener";
import { formatFullDate } from "@/utils/date.util";
import { useScopedPath } from "@/hooks/use-scoped-path";
import { useTickingNow } from "@/hooks/use-ticking-now";
import SASTLogo from "@blocks-deployment/assets/icons/SAST.svg";
import SCALogo from "@blocks-deployment/assets/icons/SCA.svg";
import DASTLogo from "@blocks-deployment/assets/icons/DAST.png";

const DEPLOYMENT_OBSERVABILITY_LOGO_ALT = "DEPLOYMENT_OBSERVABILITY.LOGO_ALT";

interface DeploymentObservabilityProps {
  builds: IPipeline[];
  viewLatestBuild?: boolean;
  /**
   * 1-based position of the first build in `builds` within the whole history. The caller
   * pages on the server, so the component cannot work this out from `builds` alone.
   */
  startIndex?: number;
  /** Total builds across every page. Defaults to what was handed in when unpaged. */
  totalCount?: number;
  /**
   * When the builds in hand were fetched, as react-query's `dataUpdatedAt`. The running
   * timer counts wall time from this instant, so it stays right for data served from
   * cache - a row reached again within the query's stale time is minutes old, and a
   * timer anchored to mount would restart from wherever that stale record left off.
   */
  dataUpdatedAt?: number;
  footerActions?: React.ReactNode;
  title?: string;
  description?: React.ReactNode;
}

interface BuildDurationProps {
  build: IPipeline;
  /**
   * The row's status, live where the row has a live one. The wording is driven by the
   * same value as the badge beside it so the two can never disagree.
   */
  status: string;
  dataUpdatedAt?: number;
}

/**
 * The line beneath a build's date: how long it has been running, or how long it took.
 *
 * The number is built from the response's own two stamps plus wall time since the
 * response landed, never from the browser's clock against a server timestamp. The two
 * stamps sit on the same server clock, so their difference is exact, and measuring only
 * the part after the fetch keeps a browser clock that disagrees with the server's out
 * of the answer.
 */
const BuildDuration = ({ build, status, dataUpdatedAt }: BuildDurationProps) => {
  const measuredMs =
    new Date(build.lastUpdatedDate).getTime() - new Date(build.createdDate).getTime();

  const isRunning = isLiveBuildStatus(status);

  // Only used where the caller supplies no fetch time - the ticker still needs
  // something to count from, and mount is the closest instant available. Held in state
  // rather than a ref because it is read while rendering.
  const [mountedAtMs] = useState<number>(() => Date.now());
  const anchorMs = dataUpdatedAt ?? mountedAtMs;

  const now = useTickingNow(isRunning);
  const liveMs = measuredMs + Math.max(0, now - anchorMs);

  // A build that finishes between polls leaves a stale `lastUpdatedDate` behind: the
  // record still says what it said at the last write. That is exactly how a deployment
  // three minutes into its run came to report "Deployed in 16s". Hold the elapsed the
  // ticker had reached until a refetch brings the real one.
  const [frozenMs, setFrozenMs] = useState<number | null>(null);
  const wasRunningRef = useRef(false);

  useEffect(() => {
    if (isRunning) {
      wasRunningRef.current = true;
      return;
    }
    // Rows already finished when they first rendered have nothing to hold. Their
    // `lastUpdatedDate` IS the finish time, and freezing here would add however long a
    // cached response had been sitting around to a duration that is already final.
    if (!wasRunningRef.current) return;
    setFrozenMs((held) => held ?? liveMs);
  }, [isRunning, liveMs]);

  // Once finished, the server's own measurement is the authority - but only once it has
  // actually arrived. Taking the larger of the two picks the held value while the record
  // is still stale, the server's the moment it catches up, and never moves backwards.
  const elapsedMs = isRunning ? liveMs : Math.max(measuredMs, frozenMs ?? 0);

  return <>{getBuildDurationLabel(status, elapsedMs)}</>;
};

const DeploymentObservability = ({
  builds,
  viewLatestBuild = false,
  startIndex = 1,
  totalCount,
  dataUpdatedAt,
  footerActions,
  title,
  description,
}: DeploymentObservabilityProps) => {
  const { t } = useT("release.deployment.details");
  const navigate = useNavigate();
  const scoped = useScopedPath();
  const actions = ["SAST", "SCA", "DAST"];
  const latestBuild = builds?.reduce((latest, current) => {
    if (!latest) return current;
    return new Date(current.createdDate) > new Date(latest.createdDate) ? current : latest;
  }, builds[0]);
  const latestBuildStatus = latestBuild?.status;

  // Subscribed to once, here, rather than inside each badge: the duration text needs the
  // same live status the badge shows, and a second subscription would be a second copy
  // of the same state to keep in step.
  const liveLatestStatus = useDeploymentStatus(latestBuild, latestBuildStatus);

  /** The status a row should present: live for the newest build, as fetched for the rest. */
  const statusOf = (build: IPipeline) =>
    latestBuild?.itemId === build.itemId ? liveLatestStatus : build.status;

  const handleDeployedItem = (repoId: string, buildId: string) => {
    navigate(scoped(`deployment/repo/${repoId}/deployment-logs/${buildId}?tab=deployment-logs`));
  };

  const sortedBuilds = [...(builds || [])].sort(
    (a, b) => new Date(b.createdDate).getTime() - new Date(a.createdDate).getTime(),
  );

  // Every build handed in is rendered. Trimming the list here would silently drop rows the
  // caller already paid a request for, and it would make the footer's range a lie.
  const displayedBuilds = sortedBuilds;

  const renderActionIcon = (action: string) => {
    switch (action) {
      case "SAST":
        return (
          <img
            src={SASTLogo}
            width={16}
            height={16}
            alt={t(DEPLOYMENT_OBSERVABILITY_LOGO_ALT, { name: "SAST" })}
            className="mr-2 h-4 w-4"
          />
        );
      case "SCA":
        return (
          <img
            src={SCALogo}
            width={16}
            height={16}
            alt={t(DEPLOYMENT_OBSERVABILITY_LOGO_ALT, { name: "SCA" })}
            className="mr-2 h-4 w-4"
          />
        );
      case "DAST":
        return (
          <img
            src={DASTLogo}
            width={12}
            height={12}
            alt={t(DEPLOYMENT_OBSERVABILITY_LOGO_ALT, { name: "DAST" })}
            className="mr-2 h-3 w-3"
          />
        );
      default:
        return null;
    }
  };
  const rows = viewLatestBuild ? (latestBuild ? [latestBuild] : []) : displayedBuilds;
  const footer = viewLatestBuild
    ? undefined
    : displayedBuilds.length === 0
      ? t("DEPLOYMENT_OBSERVABILITY.SHOWING_NONE", { total: totalCount ?? 0 })
      : t("DEPLOYMENT_OBSERVABILITY.SHOWING_RANGE", {
          from: startIndex,
          to: startIndex + displayedBuilds.length - 1,
          total: totalCount ?? displayedBuilds.length,
        });

  return (
    <DeploymentHistory
      title={title}
      description={description}
      count={title ? (totalCount ?? displayedBuilds.length) : undefined}
      embedded={viewLatestBuild}
      footer={footer}
      footerActions={footerActions}
      items={rows.map((build) => ({
        id: build.itemId,
        title: build.eventName,
        status: <DeploymentStatusBadge status={statusOf(build)} />,
        detail: t("DEPLOYMENT_OBSERVABILITY.BUILD_ID", { id: build.itemId }),
        actions: actions.map((action) => ({
          id: action,
          label: action,
          icon: renderActionIcon(action),
          onSelect: () =>
            navigate(
              scoped(
                `deployment/repo/${build.repoId}/deployment-logs/${build.itemId}?tab=${action.toLowerCase()}`,
              ),
            ),
        })),
        startedAt: build.createdDate,
        startedLabel: formatFullDate(new Date(build.createdDate)),
        duration: (
          <BuildDuration build={build} status={statusOf(build)} dataUpdatedAt={dataUpdatedAt} />
        ),
        openLabel: t("DEPLOYMENT_OBSERVABILITY.VIEW_BUILD", { id: build.itemId }),
        onOpen: () => handleDeployedItem(build.repoId, build.itemId),
      }))}
    />
  );
};

export default DeploymentObservability;
