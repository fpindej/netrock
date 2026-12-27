# Development

> **Covers:** running the app locally, the daily change loop, and adding features. **Read this if:** you have an initialized project and want to run, change, extend and verify it.

**TL;DR**
- One command starts everything: `dotnet run --project src/backend/MyProject.AppHost`. All ports derive from one base port (default 13000).
- The API has no file watcher: after backend changes, use the `api` resource's Rebuild command in the Aspire Dashboard.
- Changed an entity? Add a migration. Changed an endpoint or DTO? Run `pnpm run api:generate`.
- Run the [verify commands](#verify-before-a-pr) before you open a PR.
- Deploying? See [Before You Ship](before-you-ship.md).

The daily development loop: initialize once, then change, rebuild, regenerate and check.

```mermaid
flowchart TB
    init["Run init script once"] --> run["Run AppHost"]
    run --> code[Change code]
    code --> mig["Entity changed?<br/>dotnet ef migrations add"]
    mig --> rebuild["Backend changed?<br/>Rebuild api in the Dashboard"]
    rebuild --> gen["API changed?<br/>pnpm run api:generate"]
    gen --> verify["Run all checks"]
    verify -- "more changes" --> code
    verify -- done --> pr[Open a PR]
```

If an entity changed, add a migration; after backend changes, rebuild `api` in the Dashboard; if the API changed, run `pnpm run api:generate`; then run the [checks](#verify-before-a-pr).

## Adding a Feature

Use these Claude Code skills; run each as a slash command. For a full feature, chain `/new-entity`, `/new-endpoint`, `/gen-types` and `/new-page`.

| Skill | What it does |
|---|---|
| [`/new-entity`](../.claude/skills/new-entity/SKILL.md) | Create a backend entity with EF Core configuration and migration |
| [`/new-endpoint`](../.claude/skills/new-endpoint/SKILL.md) | Add an API endpoint to an existing feature controller |
| [`/new-page`](../.claude/skills/new-page/SKILL.md) | Create a frontend page with routing, i18n, and navigation |
| [`/add-permission`](../.claude/skills/add-permission/SKILL.md) | Add a permission constant across backend and frontend |
| [`/gen-types`](../.claude/skills/gen-types/SKILL.md) | Regenerate frontend API types from the backend OpenAPI spec |

Other skills: `/verify` runs the checks for the stacks that changed, `/polish-ui` builds or polishes a UI surface with real-browser verification, `/create-pr` opens a PR, `/review-pr` reviews one. Type `/` to list them all (19, plus the template-only `/init-verify`). Conventions load from the path-scoped rules in [`.claude/rules/`](../.claude/rules/); see [`.claude/README.md`](../.claude/README.md) for agents and hooks. Where code lives: [Architecture](architecture.md).

### Reviewing a new data path

1. Name the data owner and declare the request scope. Follow [workspace boundaries](tenant-boundaries.md) for admission, composite keys, transaction-local context and live checks. A successful account lookup or a profile cache hit cannot authorize a workspace action.
2. Keep scope binding inside reviewed service boundaries. For a new workspace table, register the table, installer and exact runtime verifier together. Test missing and changed policies using a disposable database. Prove what happens to related records during deletion, restore and rejoin.
3. Exercise two workspaces with the same labels, two accounts in one workspace and an operator without membership. Verify refusal leaves no unauthorized data, side effects, stale UI selection, message dispatch or quota charge. After a successful reservation, failed provider calls still consume quota.
4. For retries, workers, downloads and exports, identify the authority at execution time. Check cancellation, replay and scope reuse on a pooled connection. Document what crosses into files, logs, traces and external services. Use synthetic data for every example.

## Design reference

[docs/design/SPEC.md](design/SPEC.md) is the approved visual reference for every page: canvas, cards, page titles, sidebar, Home and the assistant. [workspace-study.html](design/workspace-study.html) is the study it describes, rendered in the four `study-*.png` images next to it with sample data only. Build new pages from the shared pieces that carry it (`PageHeader`, `ui/card`, `ui/button`, the semantic tokens in `themes.css`) and compare your screenshots with the study at 1440 before you call a page done.

## Customize appearance

The [palette registry](../src/frontend/src/lib/config/palettes.ts) controls the choices in Settings → Appearance. Its first entry is the default for new visitors and for browsers that remember a removed palette. Move a different entry to the top to change the default. Keep just one entry to hide the picker and use a single brand. Light, Dark and System remain available.

To add a palette, for example `ocean`:

1. Copy the Pine & Linen light and dark blocks in [themes.css](../src/frontend/src/styles/themes.css). Replace `pine` with `ocean` in all three selectors and adjust the HSL channels. The dark selectors cover both the page and the miniature preview. Keep the shared status colors unless their meaning changes across the product.
2. Add `settings_appearance_ocean` to both [English](../src/frontend/src/messages/en/auth.json) and [Czech](../src/frontend/src/messages/cs/auth.json) messages.
3. Add `{ id: 'ocean', label: m.settings_appearance_ocean }` to the registry. Use a unique, stable lowercase slug. The server supplies the IDs to the startup script so it can apply the saved palette before the first paint.
4. From `src/frontend`, run `pnpm run check` and `pnpm exec vitest run appearance.browser.test.ts`. Check the preview and keyboard focus in both modes.

The browser stores `palette` and `theme` separately in local storage and shares them across tabs on the same origin. These choices apply to all accounts using that browser profile. With storage blocked, changes last until the page reloads.

## Local Development (Aspire)

From the repository root:

```bash
dotnet run --project src/backend/MyProject.AppHost
```

This starts PostgreSQL (with pgAdmin), RustFS (S3-compatible storage), MailPit (catches all outgoing email), the API and the SvelteKit dev server. The Aspire Dashboard URL appears in the console; the Dashboard links every service, including the API docs.

### First run

- **Aspire CLI is pinned** (`AspireCliInvocationMode=DnxPinned`), so a global `aspire` on your PATH is never used. The first build downloads it through `dnx` and needs network access to nuget.org. If it fails, see [First AppHost build is slow or fails with `ASPIRE009`](troubleshooting.md#first-apphost-build-is-slow-or-fails-with-aspire009).
- **Dashboard login token.** The Dashboard requires a login token. The sign-in link that carries it is printed in the console when the AppHost starts.

### Services and ports

Aspire resources, their ports (offsets from the base frontend port) and start order. Dashed resources run only in local run mode.

```mermaid
flowchart LR
    frontend["frontend<br/>SvelteKit via pnpm<br/>:BASE"]
    api["api<br/>.NET WebApi<br/>:BASE+2"]
    db[("db<br/>PostgreSQL<br/>:BASE+4")]
    pgadmin["pgAdmin<br/>:BASE+3"]
    storage[("storage<br/>RustFS<br/>:BASE+5, console :BASE+6")]
    mailpit["mailpit<br/>SMTP :BASE+7, UI :BASE+8"]

    frontend -- "API_URL, waits for" --> api
    api -- "waits for success" --> prepare["prepare-database"]
    prepare -- "schema owner" --> db
    api -- "restricted login" --> db
    api -- "FileStorage__*, waits for" --> storage
    api -- "Email__Smtp__*, waits for" --> mailpit
    pgadmin -. "browses" .-> db

    classDef optional stroke-dasharray: 5 5
    class pgadmin,mailpit optional
```

The diagram describes local runs. The [published Aspire manifest](before-you-ship.md#upgrading-an-aspire-deployment) requires a reachable API origin and external storage.

Aspire starts `prepare-database` after PostgreSQL is ready. This process exits after preparing storage. The API waits for successful preparation, RustFS and MailPit. A failed preparation keeps the API offline. Check its logs before restarting. The frontend waits for the API and gets its address through `API_URL`. pgAdmin and MailPit run only in local run mode.

Init picks the base port (default 13000). Every service lives at an offset from it, so the stack uses base to base + 10. The three Aspire ports are set in `src/backend/MyProject.AppHost/Properties/launchSettings.json`; the rest derive from `Ports` in the AppHost `appsettings.json`. Init also writes the PostgreSQL, RustFS and MailPit SMTP ports into the WebApi `appsettings.Development.json` for [standalone runs](#running-a-second-api-instance):

| Offset | Default | Service |
|---|---|---|
| +0 | 13000 | Frontend |
| +1 | 13001 | Aspire Dashboard (`https://localhost:13001`) |
| +2 | 13002 | API |
| +3 | 13003 | pgAdmin |
| +4 | 13004 | PostgreSQL |
| +5 | 13005 | RustFS (S3 API) |
| +6 | 13006 | RustFS Console |
| +7 | 13007 | MailPit SMTP |
| +8 | 13008 | MailPit web UI |
| +9 | 13009 | Aspire Dashboard OTLP endpoint |
| +10 | 13010 | Aspire resource service |

Port conflicts show up when the AppHost starts: see [Port already in use](troubleshooting.md#port-already-in-use).

### Working on the API

There is no file watcher: after you change API code, use the `api` resource's Rebuild command in the Dashboard.

### Debugging the API

The API runs in a separate `MyProject.WebApi` process. When you debug the AppHost, your IDE may attach to the API automatically. To check, set a breakpoint in `AuthController.Login` and sign in. If it is not hit, [attach manually](#attach-manually).

**Rider** (2026.3)

1. Install or update the [Aspire plugin](https://plugins.jetbrains.com/plugin/23289-aspire/). Use 2.10.0 or later, which added support for projects built by the AppHost.
2. Select the generated **Aspire Host** run configuration for the AppHost's `https` profile, not a plain .NET project configuration.
3. Click **Debug**. The resources appear in the **Services** tool window.

**Visual Studio** (Windows)

1. Open `src/backend/MyProject.slnx`, right-click `MyProject.AppHost` and choose **Set as Startup Project**.
2. Select the `https` profile and press F5.

Aspire builds the API first and Visual Studio may build it again, so startup can be slower than from a terminal.

**VS Code**

1. Install the [Aspire](https://marketplace.visualstudio.com/items?itemName=microsoft-aspire.aspire-vscode) and [C# Dev Kit](https://marketplace.visualstudio.com/items?itemName=ms-dotnettools.csdevkit) extensions.
2. Run **Aspire: Install Aspire CLI** from the Command Palette. The extension needs `aspire` on your PATH even when the AppHost project pins its own CLI.
3. Open the repository root and run **Aspire: Configure launch.json file**. The repo does not ship a `launch.json`.
4. Press F5. The Dashboard does not open by itself: run **Aspire: Open Aspire Dashboard**.

#### Attach manually

You can attach to a running API even if you launched the AppHost from a terminal.

| IDE | Attach |
|---|---|
| Rider | **Run > Attach to Process**, pick `MyProject.WebApi` |
| Visual Studio | **Debug > Attach to Process**, pick `MyProject.WebApi.exe` |
| VS Code | Aspire view: right-click `api`, choose **Attach debugger** (Aspire extension 1.25.0 or later) |

If several instances are running, pick the one that listens on the API port: `lsof -nP -iTCP:13002 -sTCP:LISTEN` (macOS / Linux) or `netstat -ano | findstr :13002` (Windows).

Rebuild and Restart replace the API process, which ends an attached session. Attach again afterwards. To debug startup code, launch from the IDE instead of attaching.

#### Useful while debugging

URLs use the default [ports](#services-and-ports).

- **Logs and traces:** the Aspire Dashboard, per resource.
- **SQL:** set `Microsoft.EntityFrameworkCore.Database.Command` to `Information` in the WebApi `appsettings.Development.json`. It applies on save, and the queries appear in the `api` logs.
- **Background jobs:** the Hangfire dashboard at `http://localhost:13002/hangfire` (Development only, from the local machine only).
- **Email:** the MailPit web UI at `http://localhost:13008`.

### Running a second API instance

With the AppHost running, start another API process against the same PostgreSQL, RustFS and MailPit containers:

```bash
dotnet run --project src/backend/MyProject.WebApi
```

It listens on `http://localhost:5142` (launch profile `Development - http`) and needs no extra environment variables: `appsettings.Development.json` points at the Aspire ports and database, using the same restricted `app_runtime` login. Useful for concurrent requests, load tests, or debugging one instance while the other serves traffic.

- The containers stop with the AppHost, so keep it running.
- Both instances share the data and the Hangfire queue: a background job, including an email, may run in either one.
- The in-process cache is not shared, and a standalone instance sends no traces to the Aspire Dashboard.
- If you change `Ports:Frontend` or the credentials in the AppHost `appsettings.json`, update `appsettings.Development.json` to match.

### Configuration

| Where | What lives there |
|---|---|
| WebApi `appsettings.Development.json` | Log levels, rate limits, access token lifetime, CORS, seed users, and [standalone defaults](#running-a-second-api-instance) for the Aspire-managed infrastructure |
| Env vars injected by Aspire | Connection string, file storage and SMTP settings (nothing to set by hand); they override `appsettings.Development.json` |
| AppHost `appsettings.json` | Local PostgreSQL passwords and storage credentials |
| WebApi .NET User Secrets | Per-installation development JWT signing, OAuth encryption and assistant keys for the user who ran init |
| Database (admin UI) | OAuth providers and their credentials |

Both Aspire and a standalone API use the same local WebApi keys by default. An explicit `Parameters:jwt-secret` in the AppHost User Secrets still overrides the signing key for the Aspire instance. Keep the two instances aligned when testing shared sessions.

[User Secrets](https://learn.microsoft.com/aspnet/core/security/app-secrets) are local plaintext. They are outside the project and do not follow a clone. Without them Development uses sample authentication keys and the assistant stays off. Use disposable data only. To set up another machine, open **Manage User Secrets** for the WebApi project and set `Authentication:Jwt:Key` and `Authentication:ExternalProviders:EncryptionKey` to separate random values of at least 64 characters each. Use the same OAuth key for any existing local provider credentials or configure the providers again. See [assistant setup](assistant.md) and [production key management](before-you-ship.md#authentication-keys-on-upgrade).

## Database Migrations

Restore the local tools once (this installs `dotnet-ef`), then add a migration. From the repository root:

```bash
dotnet tool restore
dotnet ef migrations add <Name> \
  --project src/backend/MyProject.Infrastructure \
  --startup-project src/backend/MyProject.WebApi \
  --output-dir Persistence/Migrations
```

Restart the AppHost after adding a migration. Its one-shot preparation process applies migrations, configures row security and grants access to the runtime login. Restarting just the API checks the existing schema and refuses missing or unknown migrations. See [First Deploy](before-you-ship.md#first-deploy) for other environments.

Init generates a separate local runtime password in both development configurations. Keep it local. On reuse of the PostgreSQL volume, preparation updates only a login that carries the development marker and still meets the restricted role checks. If an unrelated `app_runtime` role already exists, preparation stops. Check the connection and the role before retrying. Do not remove a volume to resolve a login conflict.

## Frontend API Types

`v1.d.ts` is generated from the API's OpenAPI spec. After you change an endpoint or DTO, run:

```bash
cd src/frontend && pnpm run api:generate
```

It builds the backend and exports the spec through the API test host, so no running API, database or Docker is needed. CI regenerates the file and fails when the committed copy differs.

Never hand-edit `v1.d.ts`. If the command fails, see [`api:generate` fails](troubleshooting.md#pnpm-run-apigenerate-fails).

## Adding a Locale

The frontend uses [Paraglide JS](https://inlang.com/m/gerre34r/library-inlang-paraglideJs) with per-feature message files (`core`, `auth`, `admin` and others). To add a locale:

1. Add the locale code to `locales` in `src/frontend/project.inlang/settings.json`.
2. Add its label and flag to `LANGUAGE_METADATA` in `src/frontend/src/lib/config/i18n.ts`.
3. Create `src/frontend/src/messages/{locale}/` with every feature file, and translate them.

When you add i18n keys later, add them in every locale.

## Workflow changes

Pin each external GitHub Action to a full commit SHA verified in the publisher's repository. Keep the release tag in a comment for review. Review weekly Dependabot updates, including changes to scripts, tool downloads and required permissions. An action pin covers its repository contents only. Review any plugins, images and tools it fetches separately.

Start with read-only repository contents and disable checkout credential persistence. Grant extra permissions only to the job that needs them. The `changes` jobs read pull requests via the API. Only on pushes do these jobs keep read-only checkout credentials so the filter can fetch the previous commit in private repositories. CodeQL needs permission to upload results. Keep credentials and production data out of test jobs, traces and build contexts. Build images from a clean checkout.

## Verify Before a PR

Run these from the repository root (same as the Verification section in [CLAUDE.md](../CLAUDE.md)):

```bash
# Backend (run when src/backend/ changed)
dotnet build src/backend/MyProject.slnx -c Release && dotnet format src/backend/MyProject.slnx --verify-no-changes --no-restore && dotnet test src/backend/MyProject.slnx -c Release --no-build

# Frontend (run when src/frontend/, AuditActions.cs, AppPermissions.cs or ErrorMessages.cs changed)
cd src/frontend && pnpm run test && pnpm run format && pnpm run lint && pnpm run check
```

The frontend tests need Chromium. Install it once, and again after a Playwright update: `cd src/frontend && pnpm exec playwright install --only-shell chromium`.

With the AppHost running, `cd src/frontend && pnpm run test:e2e` runs the end-to-end smoke tests in a browser. CI runs them on every PR that changes the backend or the frontend. See [End-to-end smoke tests](../src/frontend/README.md#end-to-end-smoke-tests).

If the C# format check fails, run `dotnet format src/backend/MyProject.slnx`. It cannot fix naming violations; rename those by hand. The rules are in `src/backend/.editorconfig`.

### Real PostgreSQL tests

Run `bash src/backend/test-postgres.sh` with Docker, Bash and OpenSSL. It starts PostgreSQL 18 on a random loopback port, overrides any inherited test connection string and removes its own container and volumes on exit. Pass standard test options such as `--filter FullyQualifiedName~PostgresSchemaTests` to narrow the run.

The normal solution test command keeps database-free development fast. Without `TEST_POSTGRES_CONNECTION_STRING`, PostgreSQL facts and theories skip. The script and CI provision a maintenance database named `test_disposable`. The restricted-role fixture requires this explicit database name and a superuser on a server with no other application databases. It creates temporary cluster roles as well as databases. Never point this variable at a development or production server. The OpenAPI export test separately requires `OPENAPI_EXPORT_PATH` and runs during API type generation and the full CI test run.

CI fails the full backend run on any skipped test or empty test assembly. This includes intentional skips. Keep platform-specific checks in separate jobs. Initialized applications must also discover EF migrations. If you skipped migration creation during init, add your first migration before running CI. To reproduce the gate locally, run the full solution without filters. A focused filter can leave entire projects without matching tests.

```bash
(
  scratch=$(mktemp -d) || exit 1
  trap 'rm -rf "$scratch"' EXIT
  if [ ! -f init.sh ]; then export TEST_REQUIRE_MIGRATIONS=1; fi
  OPENAPI_EXPORT_PATH="$scratch/openapi.json" bash src/backend/test-postgres.sh \
    -- RunConfiguration.TreatNoTestsAsError=true xUnit.FailSkips=true
)
```

The component project shares service fixtures between fast tests and PostgreSQL cases. The disposable database fixtures live in `src/backend/tests/Postgres/`, compiled into the component and API test projects as linked sources. The restricted directory fixture runs the same [SQL installer](tenant-isolation-tests.md#directory-policies-under-a-restricted-login) as the table owner. Both test projects copy it next to their test assemblies. `WorkspaceAdmissionTests` runs in memory without the variable and on a restricted-role database with it. A configured but unusable server fails those tests instead of falling back to memory. One server per run and unique scratch databases isolate concurrent tests without a second test project or a second container manager. The restricted directory fixture generates SQL from the migrations when available and from the EF model in the template. The separate Identity fixture builds from the model in the template and applies migrations after init. Set `TEST_REQUIRE_MIGRATIONS=1` to fail the schema test if no migrations were discovered.

---

Back to the [README](../README.md) / [docs index](../README.md#documentation).
