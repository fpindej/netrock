---
description: Add a setting, secret, environment variable or typed options class - a new appsettings section or key, an Options class with validation, an AppHost WithEnvironment wiring, or a frontend server env value in .env.example / server.ts.
user-invocable: true
---

## Backend value

- Keys are `Section:Key` in appsettings and `Section__Key` as env vars (`FileStorage__Endpoint`, `Email__Smtp__Host`).
- Aspire injects infrastructure connection strings and credentials. Copy the `Authentication__Jwt__Key` wiring in `src/backend/MyProject.AppHost/Program.cs` (an `AddParameter` with a dev default under `Parameters` in the AppHost `appsettings.json`, then `.WithEnvironment(...)` on the api resource).
- `src/backend/MyProject.WebApi/appsettings.Development.json` holds only behavioral dev config plus standalone defaults that point at the AppHost's containers, so a second API instance runs without extra env vars.
- `appsettings.json` defines the full structure. Required secrets get `<UPPER_SNAKE>` placeholders there (for example `<FILE_STORAGE_SECRET_KEY>`).
- Must-configure production settings go in `docs/before-you-ship.md`.

## Typed options class

Copy `src/backend/MyProject.Infrastructure/Features/Jobs/Options/JobSchedulingOptions.cs` and its registration in `AddJobScheduling` (`Features/Jobs/Extensions/ServiceCollectionExtensions.cs`). For nested sections or cross-field rules, copy `src/backend/MyProject.WebApi/Options/RateLimitingOptions.cs` (`[Required] [ValidateObjectMembers]` on nested objects, `IValidatableObject` for cross-field rules).

- Location: `Infrastructure/Features/{Feature}/Options/` (top-level exceptions: `Infrastructure/Caching/Options`, `Infrastructure/Persistence/Options`), or `WebApi/Options/` for WebApi-only config.
- API tests run in the Testing environment (`CustomWebApplicationFactory` calls `UseEnvironment("Testing")`). A section with `[Required]` values and `ValidateOnStart` needs values in `appsettings.Testing.json` too, or the test host fails to start.
- `appsettings.Development.json` and `appsettings.Testing.json` are not published (`StripDevConfig` in `MyProject.WebApi.csproj`; `/p:StripDevConfig=false` keeps them). Production values come from `appsettings.json` and env vars only.
- Each options class has a validation test: `src/backend/tests/MyProject.Component.Tests/Validation/{Name}OptionsValidationTests.cs`, or `MyProject.Api.Tests/Validation/` for WebApi options.

## Frontend value

Copy the `TURNSTILE_SITE_KEY` flow: declare the variable in `src/frontend/src/env.ts` (`defineEnvVars`; a `schema` function that passes `undefined` through (`(input) => input`, as in `src/env.ts`) makes it optional; without a schema it must be set) -> `src/frontend/src/lib/config/server.ts` (`SERVER_CONFIG`, imports it from `$app/env/private`) -> `src/frontend/src/routes/(public)/+layout.server.ts` -> page data.

- Server-only values go in `SERVER_CONFIG`. Never re-export `server.ts` from the `#lib/config/index.ts` barrel; `index.ts` is client-safe only.
- Values the browser needs are read at runtime on the server and passed through SSR layout data, so one image works in every environment. Prefer this to build-time `PUBLIC_*` vars.
- Variables are dynamic and private by default, so they are read when the server starts. No `static: true` or `public: true` var exists today. A `static` one is inlined at build time and would need `ARG` + `ENV` in `src/frontend/Dockerfile` before `pnpm run build`, plus a `--build-arg` in `.github/workflows/docker.yml`.
- adapter-node settings (`ORIGIN`, `PROTOCOL_HEADER`, `HOST_HEADER`, `ADDRESS_HEADER`, `XFF_DEPTH`, `BODY_SIZE_LIMIT`) are read by the adapter itself; do not declare them in `src/env.ts`.
- Add every var to `src/frontend/.env.example` (documented placeholder) and `src/frontend/.env.test` (a valid value: CI copies `.env.test` to `.env` before the frontend checks).
