# Role-aware Home widgets

**Date**: 2026-12-26
**Scope**: Replace the template explainers on the dashboard with permission-aware widgets (#761, part of #758)

## Summary

Home now leads with account readiness and the next useful security step, then shows the work each user may act on: personal activity for everyone, user and role tasks for administrators, and job outcomes and recent audit events for operators. Widgets come from a registry, load and retry independently, and never request data the user lacks the permission for. The template guidance moved from the page to `docs/development.md`.

## Changes Made

| File | Change | Reason |
|------|--------|--------|
| `src/frontend/src/lib/state/widget-resource.svelte.ts` | New per-widget resource with idle, loading, ready, empty, failed and unavailable states | Independent loading and retry; tell failure, empty and no-access apart |
| `src/frontend/src/lib/components/dashboard/widgets.ts` | Widget registry (component, span, `visible(user)`) | Add or remove a widget with one entry, no layout change |
| `src/frontend/src/lib/components/dashboard/stats.ts`, `DashboardStats.svelte`, `StatTile.svelte` | Top row of four tiles by priority | Operational figures first for admins and operators, account figures for members |
| `src/frontend/src/lib/components/dashboard/resources.ts` | One resource per endpoint, gated by permission, shared by tile and widget | No unauthorized requests, no duplicate requests |
| `NextStepsWidget`, `ActivityWidget`, `AdministrationWidget`, `JobsWidget`, `AuditWidget`, `EventList`, `DashboardWidget`, `DashboardGrid` | The widgets, a shared frame and the adaptive grid | Reference hierarchy: compact KPI row, then a dense grid |
| `WelcomeGuide`, `DeveloperGuide`, `QuickActions`, `AccountStatus` | Removed with their i18n keys | Template guidance off the primary task path; replaced by the widgets |
| `docs/development.md`, `docs/architecture.md` | "Customize the dashboard" section; folder description | Where the removed developer guidance now lives |

## Decisions & Reasoning

### Client-side fetch per widget

- **Choice**: Each widget loads through `browserClient` on mount, following `ActivityLog`.
- **Alternatives considered**: Streamed promises from a `+page.server.ts` load.
- **Reasoning**: A retry must refetch one widget only; re-running a server load (`refreshAll`) reloads everything. The page itself still renders on the server, and no request leaves for a resource without its permission.

### Only server-reported figures

- **Choice**: Users and audit counts use the API `totalCount` (page size 1, the audit window from 24 hours ago); jobs and roles use their unpaged lists.
- **Alternatives considered**: Counting locked or unverified users, charts of activity.
- **Reasoning**: Totals counted from one page are wrong as soon as there is a second page, and no endpoint serves time series yet.

### Calm greeting in `PageHeader`

- **Choice**: "Welcome back, {name}" with a readiness summary as the description, through the existing `PageHeader`.
- **Alternatives considered**: A time-of-day greeting and date eyebrow as in the reference.
- **Reasoning**: The server cannot know the browser's time zone, so a time-of-day greeting would flip on hydration; `PageHeader` and the shell are separate work.

### Email verification step without its own action

- **Choice**: The pending email step points to the existing verification banner.
- **Reasoning**: The banner already owns resend with its cooldown; a second resend button would duplicate it.

## Diagrams

```mermaid
flowchart TD
    Page[dashboard/+page.svelte] --> Res[createDashboardResources user]
    Page --> Stats[DashboardStats]
    Page --> Grid[DashboardGrid]
    Grid --> Reg[getVisibleWidgets user]
    Reg --> W[Widgets]
    Stats -->|ensure| Res
    W -->|ensure / retry| Res
    Res -->|allowed by permission| API[(API)]
    Res -.->|no permission: unavailable, no request| X[No request]
```

## Follow-Up Items

- [ ] Deep links into Settings sections (2FA, activity) need anchors in the settings components.
- [ ] A "create user" deep link would need the users page to open its dialog from a URL parameter.
- [ ] Time-series endpoints would allow trend widgets without inferring from pages.
- [ ] Product review of the experiment (#758) before anything merges.
