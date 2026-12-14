# OpenAPI Document for Generated Clients

**Date**: 2026-12-14
**Scope**: A 5-PR stack for #623. It makes `/openapi/v1.json` usable for generated SDKs: stable operationIds, typed create responses with a Location header, documented responses on every endpoint, required response properties, and removal of the frontend fallbacks those make redundant.

## Summary

The spec now gives client generators what they need. Every operation has a `{Controller}_{Action}` operationId. Every declared status has a real description, and the auth endpoints list the error codes each one returns. Every non-nullable response property is `required`. The admin create endpoints return a typed `CreatedResponse` with a root-relative `Location`. The JSON the API sends and receives is unchanged, apart from the new Location header on the admin creates and the empty one dropped on register. The frontend drops the fallbacks that the stricter generated types made redundant.

## Changes Made

| PR | Change | Reason |
|----|--------|--------|
| #658 `feat/openapi-operation-ids` | `OperationIdOperationTransformer` sets `{ControllerName}_{ActionName}` when no id is set; Scalar titles operations by summary | Generated clients had path-derived method names; `v1.d.ts` had an empty `operations` map |
| #659 `feat/openapi-created-response` | `CreatedResponse { Id }` for admin create user/role, with `Location` from `Url.Action`; register returns 201 without the empty `Location:` header | The 201 bodies were anonymous and undocumented, and every create sent an empty Location |
| #660 `docs/openapi-response-docs` | A one-line `<response>` for every declared status. Auth tags list the traced error codes. Declares reachable statuses that were missing (external callback 401/404, unlink and set-password 404, 429 on logout and external providers) | The auth surface had 20 actions and no response docs |
| #661 `feat/openapi-required-response-properties` | `ResponsePropertiesRequiredSchemaTransformer` marks the non-nullable properties of `*Response` types as required, 134 of them | Every response field was optional in `v1.d.ts`, so clients guarded values the API always sends |
| #662 `refactor/frontend-drop-response-fallbacks` | Removes the redundant `??` / `?.` fallbacks; primary loads narrow `data` once; local mirror types become `Pick<AdminRole, ...>` | The fallbacks hid real contract mistakes and cluttered the components |
| #662 (same PR) | `Api.Tests` sets `InvariantGlobalization` like `WebApi`; `v1.d.ts` regenerated (component order only) | Testing the stack end to end (init a fresh project, run it, regenerate from the live API) showed the `/gen-types` export sorted two components differently from a running API. The bug predates this stack |

## Decisions & Reasoning

### operationIds from controller and action names

- **Choice**: `{ControllerName}_{ActionName}`. An id already set by `[EndpointName]` or a route `Name` is never overwritten, which is how a renamed action keeps its old id. The test only checks that ids exist and are unique.
- **Alternatives considered**: action name alone, which collides on `Login` (Auth and TwoFactor); a pinned list of every id.
- **Reasoning**: Unique by construction, and readable in generated clients. A pinned list would make every fork edit a test for each endpoint it adds, which fits a template badly. Renames still show up in the regenerated `v1.d.ts` diff.

### Root-relative Location, not CreatedAtAction

- **Choice**: `Created(Url.Action(nameof(GetX), new { id }), new CreatedResponse { Id = id })` when a read endpoint exists; otherwise 201 with no Location.
- **Alternatives considered**: `CreatedAtAction`, as the issue proposed; trusting `X-Forwarded-Host`.
- **Reasoning**: `CreatedAtAction` builds an absolute URL from `Request.Host`. The SvelteKit proxy forwards only an allowlist of request headers, without `Host`, so the browser would see the internal API host. A root-relative URL is correct behind any proxy and honours `PathBase`.

### Required marking keyed on the response type

- **Choice**: A schema transformer that applies to `*Response` types from the WebApi assembly at any depth. It marks properties that are not nullable, have no `ShouldSerialize`, and are not extension data. Nullable properties stay optional, and `ProblemDetails` (including `code`) is untouched.
- **Alternatives considered**: the C# `required` keyword (about 15 construction sites and test deserializers would change); `RespectRequiredConstructorParameters` (changes deserialization globally); skipping property sub-schemas (misses `RankRangeResponse`, which only appears nested).
- **Reasoning**: No DTO or wire change, and new response types are covered automatically. A spike in a scratch worktree confirmed the nested case before the design was chosen. Tests pin the assumptions it relies on: no schema is shared between request and response, a real serializer emits every required key, nothing is conditionally ignored, and `DefaultIgnoreCondition` is `Never`.

### Export parity with the live API

- **Choice**: The test project sets `InvariantGlobalization`, matching the WebApi project.
- **Alternatives considered**: setting `DOTNET_SYSTEM_GLOBALIZATION_INVARIANT` only in the gen-types script.
- **Reasoning**: The export test host used culture-sensitive string ordering while the API runs invariant. That sorted `AssignRoleRequest` and `CreatedResponse` differently, so `pnpm run api:generate` against a live initialized project did not reproduce the committed `v1.d.ts`. Setting it in the project covers every way the export can run (script, IDE, CI). After the fix the export is byte-identical to the live-generated file.

### Response docs trace every error code

- **Choice**: Each auth 400/401/404 tag lists only codes the action itself produces, traced from controller to service to `ErrorMessages`. Pipeline responses (`validation_failed`, `auth_not_authenticated`, `server_too_many_requests`) use one fixed wording.
- **Reasoning**: A wrong code in a public spec is worse than none. Inconsistencies found while tracing were documented as they are, not normalized (see Follow-Up Items).

## Diagrams

```mermaid
flowchart TD
    C[Controller action] --> G[Microsoft.AspNetCore.OpenApi]
    X[XML docs: summary, response] --> G
    G --> O[OperationIdOperationTransformer]
    G --> R[ResponsePropertiesRequiredSchemaTransformer]
    O --> S["/openapi/v1.json"]
    R --> S
    S --> T[OpenApiSpecTests]
    S --> V["v1.d.ts via /gen-types"]
    V --> F[Frontend reads required fields directly]
```

## Follow-Up Items

- [ ] `auth_user_not_found` maps to 400, 401 or 404 depending on the endpoint.
- [ ] Register can return 400 `auth_register_role_assign_failed` after the user is already saved.
- [ ] Account-existence signals: `user_phone_number_taken` on register, and a distinct locked-account code on login and external callback.
- [ ] Bodiless successes return 200 on some endpoints and 204 on others.
- [ ] The Admin, Jobs, OAuth providers and Users error tags do not list codes yet. 429 and the cross-origin 403 are reachable on endpoints that do not declare them; consider declaring them globally.
- [ ] Enable `@typescript-eslint/no-unnecessary-condition` so redundant fallbacks cannot come back.
- [ ] Long multi-sentence summaries make long Scalar titles; consider a one-line summary plus `<remarks>`.
