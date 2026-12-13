---
description: Add a setting, secret, environment variable or typed options class - a new appsettings section or key, an Options class with validation, an AppHost WithEnvironment wiring, or a frontend server env value in .env.example / server.ts.
user-invocable: true
---

## Backend value

- Keys are `Section:Key` in appsettings and `Section__Key` as env vars (`FileStorage__Endpoint`, `Email__Smtp__Host`).
- Aspire injects infrastructure connection strings and credentials. Copy the `Authentication__Jwt__Key` wiring in `src/backend/MyProject.AppHost/Program.cs` (an `AddParameter` with a dev default under `Parameters` in the AppHost `appsettings.json`, then `.WithEnvironment(...)` on the api resource).
- `src/backend/MyProject.WebApi/appsettings.Development.json` holds only behavioral dev config plus standalone defaults, so the API still runs without Aspire.
- `appsettings.json` defines the full structure. Required secrets get `<UPPER_SNAKE>` placeholders there (for example `<FILE_STORAGE_SECRET_KEY>`).
- Must-configure production settings go in `docs/before-you-ship.md`.

## Typed options class

Copy `src/backend/MyProject.Infrastructure/Features/Jobs/Options/JobSchedulingOptions.cs` and its registration in `AddJobScheduling` (`Features/Jobs/Extensions/ServiceCollectionExtensions.cs`). For nested sections or cross-field rules, copy `src/backend/MyProject.WebApi/Options/RateLimitingOptions.cs` (`[Required] [ValidateObjectMembers]` on nested objects, `IValidatableObject` for cross-field rules).

- Location: `Infrastructure/Features/{Feature}/Options/` (top-level exceptions: `Infrastructure/Caching/Options`, `Infrastructure/Persistence/Options`), or `WebApi/Options/` for WebApi-only config.
- API tests run in the Testing environment (`CustomWebApplicationFactory` calls `UseEnvironment("Testing")`). A section with `[Required]` values and `ValidateOnStart` needs values in `appsettings.Testing.json` too, or the test host fails to start.
- `appsettings.Development.json` and `appsettings.Testing.json` are not published (`StripDevConfig` in `MyProject.WebApi.csproj`; `/p:StripDevConfig=false` keeps them). Production values come from `appsettings.json` and env vars only.
- Each options class has a validation test: `src/backend/tests/MyProject.Component.Tests/Validation/{Name}OptionsValidationTests.cs`, or `MyProject.Api.Tests/Validation/` for WebApi options.

## Frontend value

Copy the `TURNSTILE_SITE_KEY` flow: `src/frontend/src/lib/config/server.ts` (`SERVER_CONFIG`, `$env/dynamic/private`) -> `src/frontend/src/routes/(public)/+layout.server.ts` -> page data.

- Server-only values go in `SERVER_CONFIG`. Never re-export `server.ts` from the `$lib/config` barrel; `index.ts` is client-safe only.
- Values the browser needs are read at runtime on the server and passed through SSR layout data, so one image works in every environment. Prefer this to build-time `PUBLIC_*` vars.
- No `$env/static/public` var exists today. Adding one would need `ARG` + `ENV` in `src/frontend/Dockerfile` before `pnpm run build`, plus a `--build-arg` in `.github/workflows/docker.yml`.
- Add every var to `src/frontend/.env.example` (documented placeholder) and `src/frontend/.env.test` (a valid value: CI copies `.env.test` to `.env` before the frontend checks).
