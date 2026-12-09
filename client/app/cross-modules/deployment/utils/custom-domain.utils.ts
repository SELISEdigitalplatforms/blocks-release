/** What a repository or a build carries about the domains it deploys to. */
export interface IDomainTarget {
  customDeploymentUrl?: string | null;
  /** Every custom domain, primary first. Absent on records written before several domains were allowed. */
  customDeploymentUrls?: string[] | null;
  isCustomDomainOnly?: boolean | null;
}

/** "N/A" is the placeholder some views put in place of a missing custom domain. */
const NOT_AVAILABLE = "N/A";

const usable = (url?: string | null): string | undefined => {
  const trimmed = url?.trim();
  return trimmed && trimmed !== NOT_AVAILABLE ? trimmed : undefined;
};

/**
 * Every custom domain, in list order. Mirrors the server's deploy: the list when it has entries,
 * otherwise the single field, as on older records.
 */
export const customDomains = (target?: IDomainTarget | null): string[] => {
  const list = (target?.customDeploymentUrls ?? [])
    .map(usable)
    .filter((url): url is string => Boolean(url));
  if (list.length > 0) {
    return list;
  }
  const single = usable(target?.customDeploymentUrl);
  return single ? [single] : [];
};

/** True when at least one custom domain is set. */
export const hasCustomDomain = (target?: IDomainTarget | null): boolean =>
  customDomains(target).length > 0;

/**
 * True when the deployment is served on the custom domain alone. Mirrors the server: the flag
 * only counts while a custom domain is set, otherwise the default domain is still deployed.
 */
export const isCustomDomainOnly = (target?: IDomainTarget | null): boolean =>
  Boolean(target?.isCustomDomainOnly) && hasCustomDomain(target);
