# Workspace-funded assistant requests

**Date** 2026-12-28
**Scope** Credential management, member selection, request accounting and history for #927

## Summary

Owners can store a workspace key for each approved provider and test it with a confirmed billable request. Members see the payer before sending and can choose only connections allowed by server policy, workspace settings and local grants. Existing clients retain platform and personal requests.

## Changes Made

| File | Change | Reason |
| --- | --- | --- |
| `assistant-funding-row-security.sql` and `verify-assistant-funding.sql` | Install and verify forced workspace policies | Keep credentials and counters inside the selected workspace |
| `AssistantWorkspacePolicyService.Keys.cs` | Check ownership, membership, recent sign-in for saves and expected revision | Prevent cross-workspace writes and stale replacement |
| `AssistantSettingsService.Workspaces.cs` | Resolve one payer and count the reservation by source | Preserve all four quota ceilings |
| `WorkspaceAssistantHistoryService.cs` | Seal the exact payment choice and compare both revisions on replacement | Keep a chat usable after explicit confirmation |
| `WorkspaceAssistantKeys.svelte` and `AssistantHelp.svelte` | Show owner controls and the payer in English and Czech | Identify the account charged before sending |

## Decisions & Reasoning

### Keep management and spending separate

The owner controls stored keys. A separate local grant lets a role spend a workspace key without exposing its contents or granting management rights. Platform operators configure the installation. They need a separate workspace membership to access a workspace. The server catalog supplies the approved destinations and model tiers.

### Keep a revision after removal

Removing the secret leaves a revision on the provider row. A stale browser cannot recreate the key using its original view of an empty slot. The provider may still accept the old credential elsewhere, so the owner must also revoke it upstream.

### Require consent after rotation

A different provider account can sit behind the same model name. An explicit send binds the saved chat to the payer and credential. Continuing after rotation requires the old and new revisions and the original destination. A change to another platform provider leaves the binding intact. Older servers cannot read the new sealed metadata. The [deployment guide](../assistant.md#upgrade-and-rotate-secrets) describes rollout and recovery.

## Verification

Disposable PostgreSQL tests covered overlapping memberships, operator isolation, concurrent reservations, permission changes during streaming, revocation and mixed-client history. Both initialization modes produced release builds. In a separate initialized installation, a workspace-only test and a streamed answer reached a loopback simulator. The workspace counter recorded exactly two reservations. Removal cleared the secret.

The [English desktop](assets/2026-12-28-workspace-funding/funding-owner-1440.png) and [Czech phone](assets/2026-12-28-workspace-funding/funding-owner-320.png) captures show the owner reviewing a synthetic test without exposing a key.

## Follow-Up Items

- Estimated spending remains a separate feature in #814.
