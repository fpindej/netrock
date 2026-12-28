# Workspace assistant conversations

**Date**: 2026-12-28
**Scope**: Workspace chat navigation, the model picker and opt-in history (#928, #929)

## Summary

An open chat follows its member to Home, Profile and Settings after a fresh access check. The composer shows the selected model, payer and cost warnings. Members can open recent conversations or start a saved chat while keeping temporary messages and drafts in the same tab.

## Changes Made

| File | Change | Reason |
| --- | --- | --- |
| `AssistantHost.svelte`, `assistant.svelte.ts`, `+layout.svelte` | Keep a chat in memory for one account and explicit workspace membership. Check the session and live member status before revealing it. | A local navigation command should leave the destination usable and the conversation reachable. |
| `AssistantHelp.svelte`, `AssistantModelPicker.svelte`, `assistant-models.ts` | Group models by provider and payer, warn on higher cost and confirm the exact paid selection. | Keep model IDs intact on the wire and make charges clear before sending. |
| `AssistantTranscript.svelte`, `AssistantConversations.svelte` | Separate temporary and saved exchanges. Show retention, recent chats, local title search for longer lists and explicit recovery after interrupted writes. | Avoid uploading temporary messages or repeating a paid request to discover its outcome. |
| `WorkspaceAssistantPolicyController.cs`, `WorkspaceAssistantSettings.svelte` | Return and display deployment history availability alongside the saved workspace preference. | Owners can distinguish deployment configuration from local policy and member permissions. |

## Decisions & Reasoning

### Keep authority separate from navigation

- **Choice**: Retain the workspace only after opening chat on an explicit workspace route. Hide it on navigation until both identity and scoped status checks succeed.
- **Alternatives considered**: Restore a conversation from the sidebar preference or reopen one after reload.
- **Reasoning**: A preference can be stale. Account pages cannot start a workspace session from remembered navigation. A denial invalidates older responses and clears the private view.

### Separate the initial choice from permission to charge

- **Choice**: Prefer an eligible standard platform model, then workspace, then personal. Require confirmation for workspace and personal charges. Keep a saved chat tied to its source and require approval for a changed key.
- **Alternatives considered**: Choose the first catalog entry or substitute a working key when one disappears.
- **Reasoning**: Catalog order can put a premium model first. The same model may be available through several accounts. A failed or interrupted delivery must never trigger automatic resubmission.

## Diagrams

```mermaid
flowchart TD
    Open[Explicit workspace chat] --> Verify{Account and workspace status match?}
    Verify -->|Yes| Show[Panel or expanded chat]
    Show -->|Home, Profile or Settings| Hide[Hide while rechecking]
    Hide --> Check{Same account, membership and policy?}
    Check -->|Desktop| Panel[Show panel]
    Check -->|Phone| Resume[Offer Resume chat]
    Resume --> Verify
    Check -->|No| Clear[Cancel requests and clear chat]
    Verify -->|No| Clear
    Show -->|Workspace switch or access loss| Clear
```

## Verification

The browser suite uses synthetic accounts and replies. It exercises keyboard operation, narrow landscape and portrait views, phone keyboard resizing, desktop and ultrawide layouts, revocation races, changing credentials and saved-chat recovery. A disposable initialized app with a loopback responder also covered local navigation, panel position, Back and Forward, explicit close, saved reload and mobile resume.

At 1280 × 720, the floating panel covers part of the password form. Moving focus to the current password field minimizes the panel and keeps the field focused. Resume chat verifies access and returns to the same draft.

[Before Tab](assets/2026-12-28-assistant-chats/settings-overlap.png) · [After Tab](assets/2026-12-28-assistant-chats/settings-reveal.png)

## Follow-Up Items

- [x] Verify that the Settings command sends no question and that a subsequent question on Settings has no page label.
- [x] Verify that losing access destroys the transcript and a late success cannot restore it.
- [x] Verify that a cancelled or interrupted saved exchange can be checked without resending it.
