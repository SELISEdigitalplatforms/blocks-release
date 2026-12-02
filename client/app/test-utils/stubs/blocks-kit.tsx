/**
 * Test-only double for the `@seliseblocks/genesis-os` barrel.
 *
 * The real package's barrel eagerly imports framer-motion (whose motion-utils
 * reads process.env.NODE_ENV at import time) and instantiates a signalr-backed
 * NotificationListenerService that reads runtime env at construction. Both crash
 * under the jsdom test environment. Aliasing the package to this double (see
 * vitest.config.ts) keeps the heavy design-system out of the test module graph
 * while still providing the exports app modules under test rely on.
 *
 * Layout / route / guard components are rendered as transparent passthroughs so
 * the app code around them still executes. Project / auth state comes from the
 * shared stub stores so selectors return usable values.
 */
import React from "react";
import { Outlet } from "react-router";

export {
  useProjectStore,
  useAuthStore,
  useBlocksAuthStore,
  useImpersonateStore,
} from "./blocks-kit-stores";
export {
  DEFAULT_LANGUAGE,
  SUPPORTED_LANGUAGES,
  resolveLanguage,
  registerTranslations,
  useI18nStore,
  useT,
  tStatic,
  useLanguageSwitcher,
} from "./blocks-kit-i18n";
export type { StubProject as ProjectStoreState } from "./blocks-kit-stores";

type PassthroughProps = { children?: React.ReactNode } & Record<string, unknown>;

const passthrough = (label: string) => {
  const Component = ({ children }: PassthroughProps) =>
    React.createElement(React.Fragment, null, children);
  Component.displayName = label;
  return Component;
};

type HttpClientOptions = {
  baseURL?: string | (() => string);
  blocksKey?: string | (() => string);
};

export class HttpClient {
  baseURL: HttpClientOptions["baseURL"];
  blocksKey: HttpClientOptions["blocksKey"];

  constructor(options: HttpClientOptions = {}) {
    this.baseURL = options.baseURL ?? "";
    this.blocksKey = options.blocksKey ?? "";
  }

  get<T = unknown>(): Promise<T> {
    return Promise.resolve(undefined as T);
  }
  post<T = unknown>(): Promise<T> {
    return Promise.resolve(undefined as T);
  }
  put<T = unknown>(): Promise<T> {
    return Promise.resolve(undefined as T);
  }
  patch<T = unknown>(): Promise<T> {
    return Promise.resolve(undefined as T);
  }
  delete<T = unknown>(): Promise<T> {
    return Promise.resolve(undefined as T);
  }
  stream<T = unknown>(): Promise<T> {
    return Promise.resolve(undefined as T);
  }
}

export class HttpError extends Error {
  status: number;
  errors: Record<string, string | string[]>;
  constructor(status = 0, errors: Record<string, string | string[]> = {}) {
    super(`HttpError ${status}`);
    this.status = status;
    this.errors = errors;
  }
}

export { Outlet };

export const BlocksAppLayout = passthrough("BlocksAppLayout");
export const TooltipProvider = passthrough("TooltipProvider");
export const ConsoleLayout = passthrough("ConsoleLayout");
export const ConsolePage = passthrough("ConsolePage");
export const DashboardLayout = passthrough("DashboardLayout");
export const DashboardOverview = passthrough("DashboardOverview");
export const DashboardRoute = passthrough("DashboardRoute");
export const ProjectOverviewLayout = passthrough("ProjectOverviewLayout");
export const ProjectOverviewRoute = passthrough("ProjectOverviewRoute");
export const LoginPage = passthrough("LoginPage");
export const CallbackPage = passthrough("CallbackPage");
export const ProfilePage = passthrough("ProfilePage");
export const AuthResolver = passthrough("AuthResolver");
export const ProtectedGuard = passthrough("ProtectedGuard");
export const PublicGuard = passthrough("PublicGuard");
export const AppSwitcher = passthrough("AppSwitcher");
export const ThemeSwitcher = passthrough("ThemeSwitcher");
export const UserDropdownMenu = passthrough("UserDropdownMenu");
export const EnvironmentCard = passthrough("EnvironmentCard");

export const PageHeader = ({
  title,
  description,
  actions,
  className,
}: {
  title: string;
  description?: React.ReactNode;
  actions?: React.ReactNode;
  className?: string;
}) => (
  <header className={className}>
    <h1>{title}</h1>
    {description && <p>{description}</p>}
    {actions}
  </header>
);

export const DeploymentHistory = ({
  items,
  title,
  count,
  description,
  footer,
  footerActions,
}: {
  items: {
    id: string;
    title: React.ReactNode;
    status: React.ReactNode;
    detail?: React.ReactNode;
    duration: React.ReactNode;
    startedLabel: React.ReactNode;
    openLabel: string;
    onOpen: () => void;
    actions?: { id: string; label: string; onSelect: () => void }[];
  }[];
  title?: string;
  count?: number;
  description?: React.ReactNode;
  footer?: React.ReactNode;
  footerActions?: React.ReactNode;
}) => (
  <div>
    {title && (
      <h3>
        {title} {count}
      </h3>
    )}
    {description && <p>{description}</p>}
    {items.map((item) => (
      <div
        key={item.id}
        role="button"
        tabIndex={0}
        onClick={item.onOpen}
        onKeyDown={(event) => {
          if (event.target !== event.currentTarget || (event.key !== "Enter" && event.key !== " "))
            return;
          event.preventDefault();
          item.onOpen();
        }}
      >
        <span>{item.title}</span>
        {item.status}
        <span>{item.detail}</span>
        {item.actions?.map((action) => (
          <button
            key={action.id}
            onClick={(event) => {
              event.stopPropagation();
              action.onSelect();
            }}
          >
            {action.label}
          </button>
        ))}
        <span>{item.startedLabel}</span>
        <span>{item.duration}</span>
        <button
          aria-label={item.openLabel}
          onClick={(event) => {
            event.stopPropagation();
            item.onOpen();
          }}
        >
          Open
        </button>
      </div>
    ))}
    <footer>
      {footer}
      {footerActions}
    </footer>
  </div>
);
