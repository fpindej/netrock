# Workspace isolation and the v3 upgrade

**Date**: 2026-12-27
**Scope**: Workspace administration, request and storage isolation, deployment and recovery for #590.

## Summary

New installations start with one pending workspace. A verified account accepts the first ownership offer, and operators can provision additional workspaces when the installation explicitly allows them. Existing installations require an offline cutover because account authority, assistant history and active sessions all change.

## Changes Made

| File | Change | Reason |
|------|--------|--------|
| `src/backend/MyProject.Infrastructure/Persistence/TableOwnership.cs` | Classify mapped tables and check workspace enforcement during preparation and startup. | Catch unclassified tables before serving traffic. |
| `src/backend/MyProject.Infrastructure/Tenancy/Members/WorkspaceMemberService.cs` | Use local membership IDs and mask verified addresses in the roster. | Let an owner manage access without exposing the global account directory. |
| `src/backend/MyProject.Infrastructure/Features/Assistant/Services/WorkspaceAssistantAccess.cs` | Resolve assistant access in the active workspace. | Keep model and credential decisions tied to the calling member. |
| `src/frontend/src/routes/(app)/t/[tenantId]/` | Keep each tab on its own workspace route. | A switch in one tab must leave another tab's forms in their original context. |
| [Upgrade guide](../multitenancy.md) and [cutover procedure](../workspace-cutover.md) | Reconcile existing locks, review grants, nominate the owner and verify activation. | Give operators a reproducible maintenance window and rollback plan. |

## Decisions & Reasoning

### One isolation model

- **Choice**: Use shared PostgreSQL with enforced row policies, a restricted runtime login and a separate preparation role in both modes.
- **Alternatives considered**: Application filters alone or a database per workspace.
- **Reasoning**: Direct SQL needs protection too. The shared database keeps provisioning and upgrades manageable. Policies supplement server authorization and depend on a trusted application setting the transaction context.

### Live access in each tab

- **Choice**: Tokens identify the account and session. The server resolves membership from the route and rechecks authority under lock for sensitive writes.
- **Alternatives considered**: A shared current-workspace cookie or long-lived grants in tokens.
- **Reasoning**: Two tabs can have different destinations, and a revoked membership must stop authorizing work across replicas. An old form cannot act as a replacement membership.

### Operator and owner recovery

- **Choice**: Lock immediately, freeze a workspace that loses its last recoverable owner and require separate acceptance by a verified replacement. A peer can restore an operator after a recent sign-in.
- **Alternatives considered**: Prevent the lock or reinstate ownership on account unlock.
- **Reasoning**: An incident needs immediate containment. Recovery is a trusted operator power and leaves an audit trail. Restoring platform access cannot undo workspace containment.

## Diagrams

```mermaid
flowchart TD
    A[Signed-in request] --> B{Live session?}
    B -->|No| C[Reject]
    B -->|Yes| D{Route scope}
    D -->|Platform| E[Check platform grant]
    D -->|Workspace| F{Active workspace and membership?}
    F -->|No| G[Return 404]
    F -->|Yes| H[Check local authority]
    H -->|Allowed| I[Set transaction-local scope]
    I --> J[Lock and recheck before sensitive writes]
    J --> K[Commit change and receipt together]
```

## Verification

The template and an initialized app each passed 4,620 backend tests on disposable infrastructure. The populated v2.6.3 rehearsal exercised restricted startup, owner acceptance and restart. Additional tests covered database restore, recovery, two API replicas and independent browser tabs. See the [isolation matrix](../tenant-isolation-tests.md).

The desktop captures use an isolated initialized app with synthetic accounts. The mobile fixture shows how the Czech picker distinguishes two workspaces with the same name.

[Member administration](assets/2026-12-27-workspace-release/desktop-1280-light-members.png) · [Suspension](assets/2026-12-27-workspace-release/desktop-1280-light-suspend.png) · [Mobile picker](assets/2026-12-27-workspace-release/mobile-320-dark-picker.png)

## Follow-Up Items

- [ ] Track reliable delivery of account notifications after a committed administrative change in #861.
