# Read-only Help Assistant

**Date**: 2026-12-26
**Scope**: First usable slice of #762 (epic #758): an optional, read-only help assistant behind a server-configured provider adapter, with a runtime on/off switch for platform operators.

## Summary

A signed-in user with `assistant.use` can ask a product help question and get a plain-text answer from a server-configured model. It is off by default. A platform operator with `assistant_settings.manage` turns it on and off at runtime, and an environment-level disable always wins. The UI is a reusable assistant panel component, shown on Settings for now, plus a switch on a new Platform admin page.

## Changes Made

| File | Change | Reason |
|------|--------|--------|
| `Application/Features/Assistant/*` | `IAssistantService`, `IAssistantProvider`, `IAssistantSettingsService`, DTOs, `AssistantAvailability` | Vendor-neutral adapter seam and the availability model |
| `Infrastructure/Features/Assistant/Services/AnthropicMessagesProvider.cs` | Raw-HTTP Messages API adapter, no retries, linked timeout | Real provider protocol without a new SDK dependency |
| `Infrastructure/Features/Assistant/Services/AssistantService.cs` | Gate, ask, recheck the switch, sanitize | Server-side enforcement on every question, including in-flight switch-off |
| `Infrastructure/Features/Assistant/Services/AssistantSettingsService.cs`, `Models/AssistantSetting.cs` | Single-row `AssistantSettings` table, read fresh, fail closed, audited writes | Runtime switch without redeploy or restart |
| `WebApi/Features/Assistant/*`, `WebApi/Features/Admin/AssistantSettingsController.cs` | `GET status`, `POST help`, `GET/PUT admin/assistant` | API surface |
| `Shared/ErrorType.cs`, `WebApi/Shared/ProblemFactory.cs` | `DependencyFailed` mapped to 424 | Provider failures must not look like the API being offline |
| `WebApi/Middlewares/ExceptionHandlingMiddleware.cs` | Client aborts end with 499 and an Information log | Cancelling a slow question is not a server error |
| `frontend/src/lib/components/assistant/*` | `AssistantHelp` panel, `AssistantHelpCard`, `AssistantSwitchCard`, `getAssistantAvailability` | Reusable UI the shell can mount later; one availability check for every host |
| `frontend/src/routes/(app)/admin/assistant/*`, `settings/+page.server.ts` | Platform admin page; Settings entry | Entry points |

## Decisions & Reasoning

### Read the switch fresh instead of caching it

- **Choice**: One primary-key read per question and per status call; no cache.
- **Alternatives considered**: HybridCache with invalidation on write.
- **Reasoning**: The in-process cache does not invalidate other instances. Reading fresh gives zero staleness on every instance at the cost of one cheap query, and a question already waiting on the model rechecks before answering.

### 424 for provider failures

- **Choice**: `ErrorType.DependencyFailed` mapped to 424 Failed Dependency.
- **Alternatives considered**: 502 or 503.
- **Reasoning**: `backend-monitor.ts` and `mutation.ts` treat any 502 or 503 as the API being down and switch the app to the offline page.

### Raw HTTP adapter behind an interface

- **Choice**: A typed `HttpClient` speaking the Messages API, behind `IAssistantProvider`.
- **Alternatives considered**: The official SDK package.
- **Reasoning**: Keeps the seam vendor-neutral and adds no dependency to Infrastructure. Retries are off (the shared resilience handler is removed for this client) so a slow model is not asked twice.

## Diagrams

```mermaid
flowchart TD
    Q[POST /api/v1/assistant/help] --> P{assistant.use?}
    P -- no --> F403[403]
    P -- yes --> E{Environment enabled and configured?}
    E -- no --> N404[404 assistant_not_available]
    E -- yes --> S{Switch on? read fresh, fail closed}
    S -- no --> N404
    S -- yes --> M[Provider call with timeout]
    M -- failure --> F424[424 provider code]
    M -- answer --> R{Switch still on?}
    R -- no --> N404
    R -- yes --> A[200 sanitized plain text]
```

## Follow-Up Items

- [ ] #769 mounts `AssistantHelp` as the floating panel and nav item, using `getAssistantAvailability`.
- [ ] #770 manages provider, model, key and budget.
- [ ] The SvelteKit `/api` proxy does not forward client aborts to the API, so a cancelled question still finishes on the server (its answer is discarded).
