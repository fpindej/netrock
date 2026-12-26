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

## Customize appearance

The [palette registry](../src/frontend/src/lib/config/palettes.ts) controls the choices in Settings → Appearance. Its first entry is the default for new visitors and for browsers that remember a removed palette. Move a different entry to the top to change the default. Keep just one entry to hide the picker and use a single brand. Light, Dark and System remain available.

To add a palette, for example `ocean`:

1. Copy the Pine & Linen light and dark blocks in [themes.css](../src/frontend/src/styles/themes.css). Replace `pine` with `ocean` in all three selectors and adjust the HSL channels. The dark selectors cover both the page and the miniature preview. Keep the shared status colors unless their meaning changes across the product.
2. Add `settings_appearance_ocean` to both [English](../src/frontend/src/messages/en/auth.json) and [Czech](../src/frontend/src/messages/cs/auth.json) messages.
3. Add `{ id: 'ocean', label: m.settings_appearance_ocean }` to the registry. Use a unique, stable lowercase slug. The server supplies the IDs to the startup script so it can apply the saved palette before the first paint.
4. From `src/frontend`, run `pnpm run check` and `pnpm exec vitest run appearance.browser.test.ts`. Check the preview and keyboard focus in both modes.

The browser stores `palette` and `theme` separately in local storage and shares them across tabs on the same origin. These choices apply to all accounts using that browser profile. With storage blocked, changes last until the page reloads.

## Customize the dashboard

Home is a grid of widgets that each load their own data, so one failing endpoint never blanks the page and each widget retries on its own. Everything lives in [`lib/components/dashboard/`](../src/frontend/src/lib/components/dashboard/):

- **Widgets**: [`widgets.ts`](../src/frontend/src/lib/components/dashboard/widgets.ts) lists them in display order with their column span (1, or 2 from tablet width up) and a `visible(user)` check. Remove a widget by deleting its entry; the grid packs the rest. To add one, write a component that takes `DashboardWidgetProps`, wrap it in `DashboardWidget` (title, optional "View all" link, and the loading, failed, empty and unavailable states), and add an entry.
- **Stat tiles**: [`stats.ts`](../src/frontend/src/lib/components/dashboard/stats.ts) ranks the tiles in the top row by priority and keeps the first four the user may see. Render a new key in `DashboardStats.svelte`.
- **Data**: [`resources.ts`](../src/frontend/src/lib/components/dashboard/resources.ts) creates one `createWidgetResource` per endpoint. Pass the endpoint's permission as `allowed` so a user without it sends no request. Widgets that show the same data share a resource. Show only figures the API reports (a `totalCount`, an unpaged list), never totals counted from one page.

Derive visibility from permissions (`hasPermission`, `adminRoutes[*].permission`), never from role names; the API stays authoritative. Add widget copy to `messages/{en,cs}/dashboard.json`, with plural variants for counts.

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
    api -- "connection string, waits for" --> db
    api -- "FileStorage__*, waits for" --> storage
    api -- "Email__Smtp__*, waits for" --> mailpit
    pgadmin -. "browses" .-> db

    classDef optional stroke-dasharray: 5 5
    class pgadmin,mailpit optional
```

The API waits for PostgreSQL, RustFS and MailPit before it starts. The frontend waits for the API and gets its address through `API_URL`. pgAdmin and MailPit run only in local run mode.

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

It listens on `http://localhost:5142` (launch profile `Development - http`) and needs no extra environment variables: `appsettings.Development.json` points at the Aspire ports and database, with the same dev credentials. Useful for concurrent requests, load tests, or debugging one instance while the other serves traffic.

- The containers stop with the AppHost, so keep it running.
- Both instances share the data and the Hangfire queue: a background job, including an email, may run in either one.
- The in-process cache is not shared, and a standalone instance sends no traces to the Aspire Dashboard.
- If you change `Ports:Frontend` or the credentials in the AppHost `appsettings.json`, update `appsettings.Development.json` to match.

### Configuration

| Where | What lives there |
|---|---|
| WebApi `appsettings.Development.json` | Log levels, rate limits, access token lifetime, CORS, seed users, and [standalone defaults](#running-a-second-api-instance) for the Aspire-managed infrastructure |
| Env vars injected by Aspire | Connection string, JWT key, file storage and SMTP settings (nothing to set by hand); they override `appsettings.Development.json` |
| AppHost `appsettings.json` | Parameters: PostgreSQL password, storage credentials, JWT secret |
| Database (admin UI) | OAuth providers and their credentials |

## Database Migrations

Restore the local tools once (this installs `dotnet-ef`), then add a migration. From the repository root:

```bash
dotnet tool restore
dotnet ef migrations add <Name> \
  --project src/backend/MyProject.Infrastructure \
  --startup-project src/backend/MyProject.WebApi \
  --output-dir Persistence/Migrations
```

Migrations apply automatically when the API starts in Development. For other environments, apply them yourself before deploying ([First Deploy](before-you-ship.md#first-deploy)).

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

## Verify Before a PR

Run these from the repository root (same as the Verification section in [CLAUDE.md](../CLAUDE.md)):

```bash
# Backend (run when src/backend/ changed)
dotnet build src/backend/MyProject.slnx -c Release && dotnet format src/backend/MyProject.slnx --verify-no-changes --no-restore && dotnet test src/backend/MyProject.slnx -c Release --no-build

# Frontend (run when src/frontend/, AuditActions.cs, AppPermissions.cs or ErrorMessages.cs changed)
cd src/frontend && pnpm run test && pnpm run format && pnpm run lint && pnpm run check
```

The frontend tests need Chromium. Install it once, and again after a Playwright update: `cd src/frontend && pnpm exec playwright install --only-shell chromium`.

If the C# format check fails, run `dotnet format src/backend/MyProject.slnx`. It cannot fix naming violations; rename those by hand. The rules are in `src/backend/.editorconfig`.

---

Back to the [README](../README.md) / [docs index](../README.md#documentation).
