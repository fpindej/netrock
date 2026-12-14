---
description: Regenerate src/frontend/src/lib/api/v1.d.ts from the backend OpenAPI document. Use after any backend change that reaches the spec (endpoint, route, DTO field, nullability, enum, status code, XML doc on a DTO or endpoint), or when v1.d.ts looks stale against the backend.
user-invocable: true
---

`v1.d.ts` is generated. Never hand-edit it: when generation fails, fix the cause; if you cannot, stop and report the blocker instead of writing types by hand.

## Steps

1. Run `bash .claude/skills/gen-types/scripts/generate.sh` from the repo root. It needs no running API, database or Docker, and works in the un-initialized template and in derived projects (requires `pnpm install` in `src/frontend`).
2. Read `git diff -- src/frontend/src/lib/api/v1.d.ts`. Renamed or removed schemas, fields, enum values or operations are breaking (see CLAUDE.md Breaking Changes: update every consumer in the same PR, note it in the commit body); added ones are safe.
3. Update the schema aliases in `src/frontend/src/lib/types/index.ts` when a referenced schema was renamed, removed or newly needs an alias.
4. `cd src/frontend && pnpm run check`. Errors here are consumers of a changed contract; fix them, not the types.
5. Commit `v1.d.ts` in the same commit as the backend change that caused it.

## How it works

- `generate.sh` runs the skip-by-default test `src/backend/tests/*.Api.Tests/OpenApi/OpenApiDocumentExportTests.cs` with `OPENAPI_EXPORT_PATH` set. The test boots the API through `CustomWebApplicationFactory` (Testing environment, InMemory database, mocked services), GETs `/openapi/v1.json` and writes it to that path. The script then runs `openapi-typescript` and `prettier` on it with the same options as `pnpm run api:generate`.
- `/openapi/v1.json` is mapped whenever the environment is not Production (`Program.cs`, `UseOpenApiDocumentation`), and the transformers in `WebApi/Features/OpenApi/Transformers` read no configuration, so the export produces a `v1.d.ts` identical to one generated from a live Development API. The test project sets `InvariantGlobalization` like the WebApi project, because culture-sensitive ordering would sort the components differently from a live API; keep the two in step. If you add environment- or config-dependent OpenAPI behaviour (a transformer reading options, an endpoint mapped only in Development), the export no longer matches a live API: keep the export test host in step or compare against `pnpm run api:generate`.
- XML doc text on DTOs and endpoints reaches the spec, so a doc-only change (for example the `Rank` docs or `ListUsersRequest.search`, see FILEMAP.md) also changes `v1.d.ts`.

## Live API alternative (derived projects only)

`pnpm run api:generate` in `src/frontend` fetches `http://localhost:{INIT_API_PORT}/openapi/v1.json` from a running API. init.sh/init.ps1 substitute the port (`API_PORT` = base port + 2, default 13002). In the template the placeholder makes the URL invalid and there is no runnable stack, so use the script.
