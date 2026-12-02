# Release shell

`ReleaseAppShell` connects the shared Blocks One `AppShell` and `CommandPalette`.
The sidebar and palette use the same menus (`constants/navigation-menus.constant.ts`),
including descriptions, visibility filtering, and environment-scoped paths.
The palette offers the shared navigation/theme commands and Release's actual pages.
Its search button and Cmd/Ctrl+K share one open state. Environment switches confirm
impersonation before updating the project store or navigating; repeated switches are ignored.
Pins and sidebar order use the shared browser preferences store.

`ReleaseDashboardRoute` retains the impersonation guards and right-side panel.
`ReleaseConsoleLayout` retains the root-session guards; its search opens the same palette.
The host owns the frosted content frame and page padding. Descendant page layouts must not
add a second page-sized padding. The package owns the shared overview glass markers and cross-version CSS-variable utilities.
Local UI-kit components carry the shared `data-card`, `data-skeleton`, `frost-field`,
`frost-outline`, `modal-glass`, `frost-pop`, and tab markers, keeping their existing props.

The new shell is currently an unpublished build from the local
`blocks-genesis-react/packages/compose-react` checkout on `feat/frosted-design-system`.
It must provide `AppShell`, `PageHeader`, the console helpers, and `./frosted.css`.
A registry-only `npm ci` replaces the development link; relink the built package with
`npm install --no-save --package-lock=false --ignore-scripts /path/to/blocks-genesis-react/packages/compose-react`
before running locally. Vite deduplicates React, React Query, Nuqs, and Zustand so the linked
package shares the host's contexts. See the shared package's `APP_SHELL.md`,
`FROSTED_DESIGN.md`, and `COMMAND_PALETTE.md` for its component contracts.

`release-app-shell.test.tsx` covers search, keyboard access, deduplication, and successful/failed
session switches. `release-dashboard-route.test.tsx` covers route scoping and retained guards.

The package also owns `DeploymentHistory` and the sidebar language menu. Release's
`DeploymentObservability` only adapts API data, live status/timing, routes, and paging into
that component; it does not copy the card or row layout.
