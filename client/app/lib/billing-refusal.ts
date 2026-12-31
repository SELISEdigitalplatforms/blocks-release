import { getRuntimeEnv } from "@/lib/runtime-env";
import { useProjectStore } from "@/store/project.store";

/**
 * Billing refusals: the Release server asks the Billing service before a billable operation (start a
 * build, deploy, add a custom domain) and answers HTTP 403 when the project's plan does not allow it.
 * The body is `{ isSuccess: false, errors: { billing: "<message>" }, billing: { ... } }`.
 *
 * genesis-os's HttpClient keeps only `errors` on the thrown `HttpError`, so the console sees the
 * message under `errors.billing` and nothing else. That key is enough to tell a plan refusal apart
 * from any other failure, and to offer the way out: the OS console's Subscription & usage page,
 * where the plan is changed.
 */

/** The key under `errors` that carries billing's message (the servers' `BillingGuard.ErrorKey`). */
export const BILLING_ERROR_KEY = "billing";

/**
 * The OS console's Subscription & usage page without a project: OS opens the current project's page from there (or its console
 * when it cannot tell the project). Used only when this console has no project selected.
 */
export const SUBSCRIPTION_USAGE_PATH = "/app/project/subscription-usage";

/** The OS console path of the selected project's Subscription & usage page; the project-less one when none is selected. */
export const subscriptionUsagePath = (): string => {
  const { selectedTenantGroup, selectedProject } = useProjectStore.getState();
  const projectId = selectedTenantGroup || selectedProject?.tenantGroupId;
  return projectId
    ? `/app/project/${encodeURIComponent(projectId)}/subscription-usage`
    : SUBSCRIPTION_USAGE_PATH;
};

/** True when `errors` (an `HttpError.errors`) is a billing refusal: a non-blank message under `billing`. */
export const isBillingRefusal = (errors: unknown): boolean => {
  if (typeof errors !== "object" || errors === null || Array.isArray(errors)) return false;
  const message = (errors as Record<string, unknown>)[BILLING_ERROR_KEY];
  return typeof message === "string" && message.trim().length > 0;
};

/** Billing's message from a refused request's `errors`, or `undefined` when it is not a billing refusal. */
export const billingRefusalMessage = (errors: unknown): string | undefined =>
  isBillingRefusal(errors) ? (errors as Record<string, string>)[BILLING_ERROR_KEY] : undefined;

/**
 * The OS console's Subscription & usage URL, or `null` when no OS console URL is configured.
 * `BLOCKS_OS_URL` is the console the user browses (the same one the "add repository" links use),
 * unlike `BLOCKS_OS_BASE_URL`, which is the OS host the app launcher signs in against.
 */
export const getSubscriptionUsageUrl = (): string | null => {
  let osUrl = getRuntimeEnv("BLOCKS_OS_URL").trim();
  while (osUrl.endsWith("/")) osUrl = osUrl.slice(0, -1);
  return osUrl ? `${osUrl}${subscriptionUsagePath()}` : null;
};

/** Opens the OS console's Subscription & usage page in this tab; does nothing without an OS console URL. */
export const openSubscriptionUsage = (): void => {
  const url = getSubscriptionUsageUrl();
  if (url) globalThis.location.assign(url);
};
