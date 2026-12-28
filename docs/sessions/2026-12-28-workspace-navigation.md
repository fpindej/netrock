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

## Follow-Up Items

- [ ] Check native screen reader announcements and real touch devices before release.
