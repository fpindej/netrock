# Workspace navigation

**Date** 2026-12-28
**Scope** [#914](https://github.com/fpindej/netrock/issues/914) and [#909](https://github.com/fpindej/netrock/issues/909)

## Summary

The selected workspace now owns the first group in navigation and search. Account and platform tools remain available. A platform operator can use the picker for their own memberships or open the installation directory to manage workspaces.

## Changes Made

| File | Change | Reason |
| --- | --- | --- |
| `workspace-nav.ts` | Select destinations from current authority, chat availability and the rendered view | Keep the sidebar, rail, mobile menu and command palette consistent |
| `workspaces.ts` and workspace page loads | Share admission checks with the expanded assistant | Require a matching membership before entering chat |
| `workspace-access.ts` and app layout | Recheck membership on return and every 30 seconds while visible | Remove stale controls and content when access changes |
| `WorkspacePicker.svelte` and directory | Explain invitations and disable data preloading on selection links | Keep membership and operator functions distinct |

## Decisions & Reasoning

The URL identifies the workspace in each tab. Existing query views and the roles anchor remain valid. A directory entry cannot establish ownership, local grants or assistant availability. A failed authority recheck hides workspace data while the server refreshes. Unsaved local work can be lost when verification fails.

## Browser evidence

Synthetic fixtures show [the owner view](assets/2026-12-28-workspace-navigation/workspace-access-1440.png), [collapsed navigation](assets/2026-12-28-workspace-navigation/workspace-rail.png), [search](assets/2026-12-28-workspace-navigation/workspace-commands.png) and [the Czech drawer](assets/2026-12-28-workspace-navigation/workspace-drawer-320.png). See [the browser checks](../../src/frontend/README.md#workspace-browser-checks) to reproduce them.

The directory explains [who can transfer ownership](assets/2026-12-28-workspace-navigation/workspace-ownership-1440.png) in one disclosure, also [in Czech on mobile](assets/2026-12-28-workspace-navigation/workspace-ownership-320.png). It never derives eligibility from the lifecycle badge. At 375 px the Roles link closes the drawer and focuses the card, including a second visit to the same fragment.

## Workspace header

The brand and picker share one control in the [mobile drawer](assets/2026-12-28-workspace-navigation/workspace-header-320.png) and [collapsed rail](assets/2026-12-28-workspace-navigation/workspace-header-rail.png). Small lists use a menu. With more than eight memberships, the drawer closes before the [searchable list](assets/2026-12-28-workspace-navigation/workspace-filter-320.png) receives focus. A single membership remains reachable directly from account pages.

## Keeping a workspace selected

An explicit workspace URL takes priority. A tab stores only a versioned account, workspace and membership identifier in session storage. On a fresh load, the server verifies all three before the shell shows local links on account or platform pages. During in-app navigation the shell stays mounted. It can keep showing the outgoing page's verified links during that check only for the same account and enrollment in the current directory. Sign-out, account changes, denied access and a replaced membership clear the selection. A failed check hides the tools and leaves global pages usable. The remembered selection never supplies a request scope or a chat session. The account landing page still contains invitations and ownership offers.

## Overview and roles

The [owner overview](assets/2026-12-28-workspace-navigation/workspace-overview-1440.png) leads to team management. Identifiers remain available under Technical details. [Role readers](assets/2026-12-28-workspace-navigation/workspace-role-reader.png) can inspect each role without editing it. The [mobile permission grid](assets/2026-12-28-workspace-navigation/workspace-permission-editor-320.png) lists only the local grant catalog. Roles with equal rank share one level.

The [member list](assets/2026-12-28-workspace-navigation/workspace-members-1440.png) separates status, role labels and identity checks. Ownership changes still require explicit acceptance.

## Follow-Up Items

- [ ] Check native screen reader announcements and real touch devices before release.
