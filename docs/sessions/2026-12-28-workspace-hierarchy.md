# Workspace role levels and delegated administration

**Date** 2026-12-28
**Scope** Workspace access, local role placement, member administration and ownership

## Summary

Owners can place local roles above, below or alongside one another, including on a phone or with a keyboard. Delegation starts off and applies only to lower members and roles within the delegating role's permissions. Eligible owners automatically receive every reviewed permission in their own workspace.

## Changes Made

| File | Change | Reason |
| --- | --- | --- |
| `Tenancy/Directory/WorkspaceAuthorityReader.cs` | Derive owner access and current delegating assignments inside the workspace transaction | Apply ownership changes, suspension and lock revocation on the next protected operation |
| `Tenancy/Members/WorkspaceDelegation.cs` | Check each current and proposed role against a higher delegating role | Keep displayed locks and server decisions consistent |
| `Tenancy/Roles/WorkspaceRoleService.cs` | Validate local placement and write audit receipts for changed roles | Preserve ties and reject stale moves |
| `Tenancy/Invitations/WorkspaceInvitationService.cs` | Check displayed roles and account approval before granting delegation | Keep old offers from restoring revoked authority |
| `admin/RoleDragSurface.svelte` and `workspaces/WorkspaceRoleLadder.svelte` | Share drag controls and the Move dialog | Offer relative placement with mouse, touch and keyboard |
| `workspaces/WorkspaceMembers.svelte` | Explain unavailable actions and role choices in English and Czech | Show delegates what they can safely change |
| `WorkspaceHierarchyApiTests.cs` and `e2e/workspace.spec.ts` | Exercise mixed roles, workspace switches, stale changes and transfers | Check the same rules through the API and browser |

## Decisions & Reasoning

### Keep ownership separate from stored roles

A stored owner role would require a backfill and could leave grants behind after a transfer. The approved owner receives the reviewed local catalog on each authority read. The former owner keeps their own assignments. Resource ownership, workspace policy and quotas still apply.

### Bind the grant ceiling to each delegation

Combining a member's highest rank with unrelated permissions would let a personal role widen administrative access. Each role being managed needs one higher delegating role that covers all its permissions. Delegates cannot create other delegates, lift owner suspensions or interfere with recovery.

### Recheck actions under the workspace lock

A displayed list can become stale while a dialog is open. The server verifies the acting membership, the role catalog revision and the target's current assignments. Invitation acceptance also checks the offered role's original name, grants and rank.

## Diagrams

```mermaid
flowchart TD
    Start[Read fresh workspace authority] --> Valid{Active membership and eligible owner present?}
    Valid -->|No| Deny[Reject]
    Valid -->|Yes| Target{Self or owner target?}
    Target -->|Yes| Deny
    Target -->|No| Owner{Approved owner?}
    Owner -->|Yes| Check[Check preconditions and operation rules]
    Owner -->|No| Delegate{Verified delegation and eligible target?}
    Delegate -->|No| Deny
    Delegate -->|Yes| Roles{All current and proposed roles covered?}
    Roles -->|No| Deny
    Roles -->|Yes| Check
    Check -->|Current and allowed| Save[Write and audit atomically]
    Check -->|Stale or blocked| Deny
```

## Follow-Up Items

- Existing projects should apply the two additive columns and review owner access before upgrading. See [the upgrade instructions](../multitenancy.md#upgrading-an-existing-project).
