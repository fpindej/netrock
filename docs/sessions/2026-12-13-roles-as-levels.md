# Roles as Levels

**Date**: 2026-12-13
**Scope**: A 7-PR stack for #603 that shows role order as levels instead of rank numbers in the admin UI: per-role authority on the roles API, a user role-assignment read model, a placement API, the roles page as levels with a Move dialog, a Position card on role detail, user detail by level, and mouse drag and drop.

## Summary

The admin UI no longer asks anyone to type or compare rank numbers. Roles that share a rank form a level, and an admin moves a role above, onto, or below another role's level, or to No authority, through a Move dialog or by dragging it with a mouse. The backend still stores and returns the integer `rank` in every response. A new placement API picks the rank, spaces out other roles when no rank is free, and never changes the order of any other pair of roles.

## Changes Made

| PR | Change | Reason |
|----|--------|--------|
| #639 `feat/roles-authority-api` | Role list gains `canManage`, `canEditDescription`, `heldByCaller`, `lockReason`, `missingPermissions`; role detail gains `heldByCaller`, `lockReason`, `missingPermissions`, `rankRange`, `hasUnverifiedHolders`, `grantablePermissions`; new `GET /api/v1/admin/roles/authority` (caller rank, highest roles, `canManageRoles`, `newRoleRankRange`, `tenantRankCeiling`) | The UI reads every lock from the server instead of re-deriving the authority rules |
| #640 `feat/user-role-assignment-api` | `GET /api/v1/admin/users/{id}/role-assignment`: relation (`Self`, `CallerOutranks`, `SameRank`, `TargetOutranks`), both ranks, `targetHighestRoles`, account flags, current roles and assignable roles with reasons | User detail needs one server-computed answer to "what may I do with this user's roles" |
| #650 `feat/roles-placement-api` | `GET /api/v1/admin/roles/{id}/placements` and `PUT /api/v1/admin/roles/{id}/position` backed by `RolePlacementCalculator`; `callerHighestRoles` added to the role-assignment read model | Moving relative to roles replaces typing a rank; the read model and the move share one rule. User detail names the caller's highest roles instead of showing a number |
| #641 `feat/roles-rank-ladder` | Roles page as a ladder of levels with a "You are here" boundary, Move on each card, shared `RolePlacementDialog` and `RolePlacementPicker`; Create Role has no rank field, so new roles start in No authority | Levels read at a glance; one place to move a role from |
| #642 `feat/role-detail-rank` | `RolePositionCard` on role detail: a summary in words, nearby levels, impact on users, Move, and one read-only `API rank: N` line | The detail page explains a role's place without numbers; the one rank line helps API consumers match the UI to responses |
| #643 `feat/user-detail-rank-assignment` | User detail compares the caller and user by highest role, and lists assignable roles highest level first | Consistent with the levels wording; all flags come from #640 |
| #651 `feat/roles-drag-reorder` | Mouse-only drag and drop on the roles page through `role-drag.ts` (`createRoleDrag`, `createRoleDragPointer`), `RoleDropGap` and `RoleDropZone` | A faster path for mouse users; it calls the same `submitRolePlacement` as the Move dialog |

Frontend modules shared across the stack:

| Module | Role |
|--------|------|
| `$lib/utils/role-placement.ts` | Move dialog wording: labels, lock reasons, the "After the move" preview |
| `$lib/utils/role-position.ts` | Role detail wording: summary, nearby levels, impact |
| `$lib/components/admin/role-placement.ts` | Loads places and submits a move; branches on the error code |
| `$lib/components/admin/role-drag.ts` | Drag state machine and pointer layer |
| `$lib/components/admin/role-errors.ts` | Error codes worded as levels |

## Behaviour Changes

- New endpoints: `GET /api/v1/admin/roles/authority`, `GET /api/v1/admin/users/{id}/role-assignment`, `GET /api/v1/admin/roles/{id}/placements` (`roles.view`), `PUT /api/v1/admin/roles/{id}/position` (`roles.manage`, `AdminMutations` rate limit).
- New error codes, all 400: `roles_position_anchor_not_found`, `roles_position_no_room`, `roles_position_conflict` (nothing changed, the caller can retry). A move otherwise answers with the same codes as a rank update.
- A move audits `AdminUpdateRole` for the moved role (`rank`, `previousRank`, `anchorRoleId`, `placement`, `respacedRoleIds`) and one more for each shifted role (`respacedFor`).
- `rank` stays in every role response. The Create Role and role update endpoints still accept `rank`; only the frontend stopped sending it.

## Decisions & Reasoning

### Levels, not rank numbers, in the admin UI

- **Choice**: Show role order as levels; roles with equal rank share a level and neither outranks the other. The only number left is one read-only `API rank: N` line on role detail.
- **Alternatives considered**: The number-based UI (a rank field and rank badges); levels with a "show numbers" toggle
- **Reasoning**: A browser walkthrough of the number-based UI showed admins had to do arithmetic to know who outranks whom and which numbers were free. A toggle would keep two mental models alive and double the UI to test. The API keeps integers, so integrations lose nothing.

### Place relative to a role; the server picks the rank

- **Choice**: `Above`, `SameAs` or `Below` an anchor role, or `NoAuthority` (rank 0) without one. `Above`/`Below` take the midpoint of the gap.
- **Alternatives considered**: Clients send a target rank
- **Reasoning**: Clients cannot know which ranks are free or allowed without re-implementing the rules. Relative placement says what the admin means and survives other roles moving.

### One pure calculator for the read model and the move

- **Choice**: `RolePlacementCalculator` (pure, no queries or logs) backs both `ListOptions` (the placements read model) and `Evaluate` (the move). Each place carries `canPlace`, the first `lockReason`, `isCurrent` and `respacedRoleCount`.
- **Alternatives considered**: Separate checks in the read model and in the endpoint
- **Reasoning**: A place the read model offers is exactly a move the endpoint accepts. The calculator is unit-tested without a database.

### Respacing that never reorders

- **Choice**: When a gap holds no free integer, the levels below shift down first; only if that fails, the levels above shift up. A level moves as a whole and only when every role on it is a tenant custom role above 0 that the caller manages. Raising requires verified holders. More than 100 shifted roles is `roles_position_no_room`.
- **Alternatives considered**: Renumber all roles; refuse when the gap is full
- **Reasoning**: Shifting down first avoids raising roles, which has the verified-holder rule. `PreservesOrder` checks that no other pair of roles changes order, merges or splits, and the service checks it again before saving. The cap bounds the work and the audit volume of one move.

### Serializable move with re-check and one save

- **Choice**: `SetRolePositionAsync` runs inside `CommitRoleChangeAsync` at `Serializable`. Each attempt re-reads the catalog, the caller and unverified holders, recomputes, re-checks that the tracked rows still match, writes new concurrency stamps and saves once. Exhausted retries become `roles_position_conflict`.
- **Alternatives considered**: Optimistic concurrency only; a 409 status
- **Reasoning**: The move reads every rank, so only serializable isolation catches a concurrent move that changes what it read. 400 with a code matches the rest of the role API; the frontend branches on the code, not the status, and reloads the places on `roles_position_conflict`, `roles_position_anchor_not_found` and `validation_failed`.

### Locks come from the server

- **Choice**: `RolePlacementLockReason` (`RolesManageNotHeld`, `SystemRoleFixed`, `RankAtOrAboveCaller`, `PermissionsNotHeld`, `CurrentPosition`, `AtOrAboveCallerRank`, `HoldersNotVerified`, `NoRoom`) is an open set; clients treat an unknown value as locked.
- **Alternatives considered**: Derive locks in the frontend from ranks and permissions
- **Reasoning**: The frontend only words the reasons. It cannot drift from the rules, and new reasons do not break old clients.

### Drag and drop as progressive enhancement

- **Choice**: Drag works with a mouse only, on devices with a fine pointer that can hover. Touch, keyboard and screen reader users use Move. A drop goes through the same `submitRolePlacement` as the dialog.
- **Alternatives considered**: Drag as the only way to reorder; touch drag
- **Reasoning**: Move is accessible and works everywhere. Drag adds speed for mouse users without becoming a second code path with its own rules.

## Verification

- Backend at the top of the stack: Unit 144, Architecture 24, Api 520, Component 1586 (15 skipped).
- Frontend at the top of the stack: 819 tests, lint and svelte-check.
- Browser tests on `init.sh` instances as Superuser, a custom `RoleManager` and Admin, at 1440, 768, 375 and 667x375, light and dark, English and Czech. They found and fixed two bugs:
  - A small nudge on a drag handle could move a role. Gap rows appearing when the places loaded shifted the layout under the pointer. Fixed with zero-height gap overlays, so nothing moves, and an arming rule: the pointer must move 8px after the places appear, or after a scroll moves the highlighted place away, before a place takes a drop.
  - The Move dialog scrolled in phone landscape. `sr-only` labels were positioned against the dialog and stretched it. Fixed, plus a `landscape-short` variant that puts the list and the preview side by side with minimum heights.

Roles page, desktop, as a custom role manager:

![Roles page at 1440px](assets/2026-12-13-roles-as-levels/roles-page-desktop.png)

Roles page at 375px, dark:

![Roles page at 375px in the dark theme](assets/2026-12-13-roles-as-levels/roles-page-375-dark.png)

Move dialog, desktop and 667x375 landscape:

![Move dialog at 1440px](assets/2026-12-13-roles-as-levels/move-dialog-desktop.png)

![Move dialog at 667x375](assets/2026-12-13-roles-as-levels/move-dialog-667x375.png)

Drag over a new-level gap:

![Drag indicator over a gap](assets/2026-12-13-roles-as-levels/drag-new-level-light.png)

Role detail Position card:

![Role detail Position card](assets/2026-12-13-roles-as-levels/role-detail-position-card.png)

## Follow-Up Items

- [ ] The UI locale leaks between visitors. This predates the stack.
- [ ] Some older controls are 36px, below the 44px touch target minimum
- [ ] Role detail nits: the "This role" marker position on a shared level, level row heights, and the "You" badge style
- [ ] The stacked PRs get CI only after each is retargeted to `master`
