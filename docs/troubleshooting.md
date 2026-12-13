# Troubleshooting & FAQ

> **Covers:** exact error messages and their fixes, grouped by area. **Read this if:** something failed and you have an error message.

**TL;DR**
- App will not start locally? Work through the [triage chart](#the-app-will-not-start) first.
- Otherwise search this page (Ctrl+F) for the exact error text you see.
- Ports live in [Development: Services and ports](development.md#services-and-ports).
- Production configuration lives in [Before You Ship](before-you-ship.md).

---

## The App Will Not Start

Local triage when `dotnet run --project src/backend/MyProject.AppHost` does not give you a working app. Answer the questions in order; each box names the entry that fixes it.

```mermaid
flowchart TD
    Q1(["1: Is Docker running?"])
    Q2(["2: Build fails with ASPIRE009?"])
    Q3(["3: Port 'already in use' or 'already allocated'?"])
    Q4(["4: API cannot reach the database?"])
    Q5(["5: /api calls return 502 or 503?"])
    Q6(["6: API stops at startup naming roles?"])
    E1["Docker is not running"]
    E2["First AppHost build is slow or fails with ASPIRE009"]
    E3["Port already in use"]
    E4["Database connection fails under Aspire"]
    E5["Frontend cannot reach the API with standalone pnpm dev"]
    E6["Multitenancy: Database and First Start"]

    Q1 -- no --> E1
    Q1 -- yes --> Q2
    Q2 -- yes --> E2
    Q2 -- no --> Q3
    Q3 -- yes --> E3
    Q3 -- no --> Q4
    Q4 -- yes --> E4
    Q4 -- no --> Q5
    Q5 -- yes --> E5
    Q5 -- no --> Q6
    Q6 -- yes --> E6
```

1. [Docker is not running](#docker-is-not-running)
2. [First AppHost build is slow or fails with `ASPIRE009`](#first-apphost-build-is-slow-or-fails-with-aspire009)
3. [Port already in use](#port-already-in-use)
4. [Database connection fails under Aspire](#database-connection-fails-under-aspire)
5. [Frontend cannot reach the API with standalone `pnpm dev`](#frontend-cannot-reach-the-api-with-standalone-pnpm-dev)
6. [Multitenancy: Database and First Start](multitenancy.md#database-and-first-start) (rare: after an upgrade or a manual database edit)

Nothing matches? See [Still Stuck?](#still-stuck). The API stops in production? See [Production](#production).

---

## Quick Checks

| Command | Expect |
|---|---|
| `curl http://localhost:13002/health/live` | A response from the API (base port + 2). |
| `docker info` | Succeeds. |
| `dotnet --version` | 10.0 or later (`global.json`). |
| `node --version` | 24 or later. |
| `pnpm --version` | 10.x. If `pnpm` is not found, run `corepack enable`. |

---

## Init Script

### Permission denied running `init.sh`

**Cause:** `init.sh` is committed as executable, so this only happens after a ZIP download or on a filesystem that lost the execute bit. **Fix:** `chmod +x init.sh`, then `./init.sh`.

### PowerShell execution policy blocks `init.ps1` (Windows)

The message contains `running scripts is disabled on this system`.

**Cause:** Windows defaults to the `Restricted` execution policy. **Fix:** from the repository root, use one of:

```powershell
# Bypass for this session only
Set-ExecutionPolicy -Scope Process Bypass
.\init.ps1

# Bypass inline (use pwsh instead of powershell on PowerShell 7)
powershell -ExecutionPolicy Bypass -File .\init.ps1
```

### `init.ps1 is not digitally signed` after downloading a ZIP (Windows)

**Cause:** files extracted from a downloaded ZIP carry the Mark of the Web, so `RemoteSigned` refuses them. Cloning with git does not set this mark. **Fix:** `Unblock-File .\init.ps1`, then `.\init.ps1`.

### No interactive console detected

`No interactive console detected - using the default options.`

**Cause:** the options checklist needs a real console; with piped or redirected input (CI, `echo | .\init.ps1`, some remoting hosts) the script uses the defaults. **Fix:** pass flags instead, for example `.\init.ps1 -Name MyApi -Yes -NoBuild -NoAspire`.

### Project name rejected

`Project name must start with uppercase letter and contain only alphanumeric characters`

**Fix:** match `^[A-Z][a-zA-Z0-9]*$`. Valid: `MyAwesomeApi`, `TodoApp`. Invalid: `my-app`, `todo_app`, `123App`.

---

## Aspire and Local Services

[Docker](#docker-is-not-running) / [Port in use](#port-already-in-use) / [ASPIRE009](#first-apphost-build-is-slow-or-fails-with-aspire009) / [Database connection](#database-connection-fails-under-aspire) / [No traces](#dashboard-not-showing-traces) / [Storage bucket](#storage-bucket-not-created) / [Old MinIO volume](#old-minio-storage-volume-left-behind-after-upgrading)

### Docker is not running

**Cause:** Aspire runs PostgreSQL, RustFS, pgAdmin and MailPit as containers. **Fix:** start Docker, then check that `docker info` succeeds.

### Port already in use

The message contains `port is already allocated`, `address already in use` or `EADDRINUSE`.

**Cause:** another process, or another Aspire project, holds one of the ports derived from the base port ([full map](development.md#services-and-ports)). Init never binds ports, so this shows up when the AppHost starts. **Fix:** stop the other process or Aspire run:

```bash
lsof -i :13000                   # macOS / Linux
netstat -ano | findstr :13000    # Windows
```

### First AppHost build is slow or fails with `ASPIRE009`

**Cause:** `dotnet run --project src/backend/MyProject.AppHost` hands off to the Aspire CLI (`aspire run`) through `dnx`, pinned to the `Aspire.Hosting.AppHost` version. The first build on a machine provisions the CLI bundle from nuget.org; if that takes longer than 120 seconds, the build fails with `ASPIRE009`.

**Fix:** provision the bundle manually with the `Aspire.Hosting.AppHost` version from `src/backend/Directory.Packages.props`, then build again:

```bash
dotnet dnx --yes aspire.cli@<aspire-version> -- setup
```

`ASPIRE_SUPPRESS_CLI_RUN_HOOK=1` runs the AppHost as a plain `dotnet run` process instead; the build still needs the bundle.

### Database connection fails under Aspire

**Cause:** Aspire injects `ConnectionStrings__Database`, which overrides the standalone defaults (`localhost:5432`) in `appsettings.Development.json`. **Fix:**

1. Unset `ConnectionStrings__Database` in your shell.
2. Start through the AppHost, not the API project on its own.
3. In the Aspire Dashboard, check that `db` is healthy and see the injected value in the `api` resource's environment tab.

### Dashboard not showing traces

**Cause:** only the AppHost sets `OTEL_EXPORTER_OTLP_ENDPOINT`, so a standalone API run exports nothing. **Fix:** start with `dotnet run --project src/backend/MyProject.AppHost`.

### Storage bucket not created

**Cause:** the API creates the bucket on the first S3 health check (`/health` or `/health/ready`) or the first upload, whichever comes first. If it is still missing after that, storage did not initialize or the bucket name does not match the configuration. **Fix:** check the `api` logs in the Aspire Dashboard for file storage errors, then open the RustFS Console from the `storage` resource's `console` endpoint (sign in with the `storage-user` / `storage-password` AppHost parameters).

### Old MinIO storage volume left behind after upgrading

Only for projects created before the switch from MinIO to RustFS.

<details>
<summary>Cause and fix</summary>

MinIO kept its data in `<project-slug>-storage-data`; RustFS uses `<project-slug>-rustfs-data`, and old files such as avatars are not migrated. Remove the unused volume:

```bash
docker volume rm <project-slug>-storage-data
```

</details>

---

## Backend

[`dotnet-ef` not found](#dotnet-ef-not-found) / [Restore errors](#dotnet-build-fails-after-pulling-nu1xxx--restore-errors) / [Pending model changes](#ef-core-model-changes-not-reflected) / [Disposed context](#cannot-access-a-disposed-context) / [Tests: connection refused](#tests-fail-with-connection-refused)

### `dotnet-ef` not found

`Could not execute because the specified command or file was not found.`

**Cause:** the EF Core CLI is a local tool in `.config/dotnet-tools.json` that is not restored yet. **Fix:** run `dotnet tool restore` from the repository root.

### `dotnet build` fails after pulling (`NU1xxx` / restore errors)

**Cause:** dependencies changed and packages are not restored. **Fix:** from the repository root:

```bash
dotnet restore src/backend/MyProject.slnx
dotnet build src/backend/MyProject.slnx
```

### EF Core model changes not reflected

The message contains `has pending changes`.

**Cause:** you changed an entity without adding a migration. In Development the API applies pending migrations at startup, so the schema follows your model only once a migration exists. If your deployment manages the schema some other way, this entry may not apply. **Fix:** add a migration ([Database Migrations](development.md#database-migrations)), then use Rebuild on the `api` resource in the Aspire Dashboard.

### Cannot access a disposed context

The message contains `Cannot access a disposed context` (`ObjectDisposedException`).

**Cause:** a missing `await` on an async EF Core call, so the `DbContext` is disposed before the query completes. **Fix:** `await` every EF Core call (`ToListAsync`, `FirstOrDefaultAsync`, `SaveChangesAsync` and so on), and look for fire-and-forget calls or methods missing `async`.

### Tests fail with "connection refused"

**Cause:** tests need no containers: Component and API tests use the EF Core InMemory provider, and `appsettings.Testing.json` turns off caching and Hangfire. Something still reaches for PostgreSQL, usually a fixture or a service the test infrastructure did not replace. **Fix:** check that you run the right test project and that `CustomWebApplicationFactory` (API tests) or `TestDbContextFactory` (Component tests) is set up correctly.

---

## Frontend

[Lockfile](#pnpm-install-fails-or-produces-a-different-lockfile) / [Paraglide module](#paraglide-messages-module-not-found) / [`m.xxx`](#mxxx-is-not-a-function-or-every-message-is-missing) / [i18n key](#i18n-key-not-found) / [`v1.d.ts`](#v1dts-is-out-of-date) / [`api:generate`](#pnpm-run-apigenerate-fails-fetch-failed--econnrefused) / [Proxy 502/503](#frontend-cannot-reach-the-api-with-standalone-pnpm-dev)

### `pnpm install` fails or produces a different lockfile

**Cause:** the project pins pnpm through corepack (`packageManager` in `package.json`); another pnpm version changes the lockfile, and CI installs with `--frozen-lockfile`. **Fix:**

```bash
cd src/frontend
corepack enable
pnpm install
```

### Paraglide messages module not found

`Cannot find module '$lib/paraglide/messages' or its corresponding type declarations.`

**Cause:** Paraglide generates `src/lib/paraglide/`, and it has not run yet. **Fix:** run `pnpm dev` or `pnpm run build` once, or compile it:

```bash
cd src/frontend
pnpm exec paraglide-js compile --project ./project.inlang --outdir ./src/lib/paraglide
```

### `m.xxx is not a function` or every message is missing

`TypeError: m.xxx is not a function`

**Cause:** Paraglide compiled without its inlang plugins, so it found no messages. `project.inlang/settings.json` loads the plugins (pinned devDependencies) from `./node_modules/`, so they are missing when `node_modules` is missing or was installed with `--prod`. **Fix:** run `pnpm install` in `src/frontend`, then the compile command above.

Keep `modules` in `settings.json` pointing at `./node_modules/...` paths. `src/inlang-settings.test.ts` fails if a module is a URL or is not a devDependency.

### i18n key not found

**Cause:** the key is missing from a locale. **Fix:** add it to the matching feature file (`core`, `dashboard`, `auth`, `admin`, `jobs`, `audit`, `2fa`, `oauth`, `avatars`) in every locale: `src/frontend/src/messages/{locale}/{feature}.json`. Locales are set in `project.inlang/settings.json`.

### `v1.d.ts` is out of date

The message contains `Property 'xxx' does not exist on type` after a backend DTO or endpoint change.

**Cause:** `v1.d.ts` is generated from the running API's OpenAPI spec and was not regenerated. **Fix:** with the API running, run `cd src/frontend && pnpm run api:generate` ([Frontend API Types](development.md#frontend-api-types)). Never hand-edit `v1.d.ts`.

### `pnpm run api:generate` fails (`fetch failed` / `ECONNREFUSED`)

**Cause:** the script fetches the OpenAPI spec from the running API, which is down or on another port. **Fix:**

1. Start the API: `dotnet run --project src/backend/MyProject.AppHost`, or from your IDE.
2. Check it answers: `curl http://localhost:<API_PORT>/openapi/v1.json`.
3. If the port differs, update the `api:generate` script in `src/frontend/package.json`.

### Frontend cannot reach the API with standalone `pnpm dev`

`/api` calls return `502` or `503`.

**Cause:** the SvelteKit proxy forwards `/api/*` to `API_URL` and cannot reach it. **Fix:** under Aspire, the AppHost injects `API_URL`, so check the `api` resource and its logs. With standalone `pnpm dev`, start the API too; `pnpm dev` does not start it. `API_URL` comes from `src/frontend/.env.local` and falls back to the API port init chose. If you changed the API port, set `API_URL` in `src/frontend/.env.local` to the new port. If the file is missing (for example in a clone of an already-initialized repo), create it first with `cp src/frontend/.env.example src/frontend/.env.local`, then edit `API_URL`.

---

## Auth and Sessions

### 401 after logging in successfully

A `401` with ProblemDetails `code: auth_not_authenticated`.

**Cause:** the HttpOnly session cookies are not set or not sent back. They use `SameSite=None` and `Secure`, which needs HTTPS in production. Usually the frontend and API do not share an origin and requests skip the SvelteKit proxy, the site runs on plain HTTP, or the CORS allowed origins are wrong. **Fix:** in DevTools, open the Network tab and look for `Set-Cookie` on the login response. If the cookie is set but not sent later, check its `Domain`, `Path`, `SameSite` and `Secure` attributes.

### Token refresh loops / unexpected redirect to login

**Cause:** on a 401 with code `auth_not_authenticated`, the frontend runs one shared `POST /api/auth/refresh` and replays the request once; other 401s pass through. If the refresh fails, the user goes to `/login`. **Fix:**

1. Check the refresh token cookie: it may have expired or been revoked by reuse detection. Reuse warnings in the API logs can mean a security event.
2. A 401 right after a successful refresh: check that the backend challenge still returns `auth_not_authenticated`.
3. Signed out everywhere after opening several tabs: `Authentication:Jwt:RefreshToken:ReuseGracePeriod` (default 30 seconds) must not be `0`.

Session details: [Security](security.md).

### Permission changes not taking effect

**Cause:** permissions travel in the access token. Changing roles or role permissions rotates the affected users' security stamps, so the old token gets a 401 (`auth_not_authenticated`), the client refreshes, and the new token carries the change. The bundled frontend refreshes silently. Each API process caches the stamp for up to 5 minutes, and only the process that made the change evicts its entry. **Fix:**

1. With several API instances, allow up to 5 minutes (see [Security: What You Still Own](security.md#what-you-still-own)).
2. In a custom client, refresh the access token on `auth_not_authenticated`.
3. Platform permissions (`jobs.*`, `oauth_providers.*`) never take effect on a tenant role; only the Superuser, the platform operator, holds them. See [Multitenancy: Database and First Start](multitenancy.md#database-and-first-start).

---

## CI

### Jobs are skipped

**Cause:** a job runs only when its paths changed (`ci.yml` uses [`dorny/paths-filter`](https://github.com/dorny/paths-filter); the image build is a separate `docker.yml`). **Fix:** expected. To force a run, push a change to a matched path or re-run the workflow.

| Job | Workflow | Runs when these change |
|---|---|---|
| Backend | `ci.yml` | `src/backend/**`, `global.json` |
| Frontend | `ci.yml` | `src/frontend/**`, `AuditActions.cs`, `AppPermissions.cs` (the frontend tests check every audit action has a label and every admin page's scope matches its permission's) |
| Docker | `docker.yml` | Dockerfiles, backend `.csproj` files, `src/backend/Directory.Packages.props`, `src/frontend/package.json`, `src/frontend/pnpm-lock.yaml` |

### Docker build fails in CI

**Cause:** a Dockerfile path or build context does not match `.github/workflows/docker.yml`. **Fix:** keep `src/backend/MyProject.WebApi/Dockerfile` (context `src/backend`) and `src/frontend/Dockerfile` (context `src/frontend`), or update the workflow.

### Where is the coverage report?

In the job summary of the backend run in GitHub Actions. CI does not post it on the pull request.

---

## Production

Configure production with [Before You Ship](before-you-ship.md#must-do); it lists every required variable. A startup message naming roles: see [Multitenancy: Database and First Start](multitenancy.md#database-and-first-start).

### API refuses to start with `AllowAllOrigins`

The message starts with `AllowAllOrigins is enabled in a non-development environment.`

**Cause:** `AllowAllOrigins` is `true` outside Development; the API refuses to start on purpose. **Fix:** turn it off and set `Cors__AllowedOrigins__0` to your production domain (CORS row in [Must Do](before-you-ship.md#must-do)).

### SvelteKit CSRF errors in production (`403 Cross-site POST form submissions are forbidden`)

**Cause:** behind a TLS-terminating reverse proxy, SvelteKit needs `ORIGIN`, or it rejects form submissions. **Fix:** set `ORIGIN=https://your-domain.com` on the frontend container.

### API proxy rejects cross-origin requests

A `403` ProblemDetails with `Cross-origin requests are not allowed`.

**Cause:** the SvelteKit `/api` proxy rejects state-changing requests whose `Origin` is neither the app's own nor in `ALLOWED_ORIGINS`. **Fix:** add the extra origins (for example `www` next to the apex domain) to `ALLOWED_ORIGINS` on the frontend container, comma-separated. It does not affect SvelteKit's form CSRF check.

---

## FAQ

### Which user should I log in as?

The Superuser seeded with the credentials you gave init (defaults: `superuser@test.com` / `Superuser123!`, also in the [README Quick Start](../README.md#quick-start)), configured under `Seed:Users` in `appsettings.Development.json`. It is the platform operator, the only role that sees the Platform section of the admin UI (background jobs, OAuth providers). The API never assigns the Superuser role, so add more operators through `Seed:Users`. Create users with lower roles to test authorization; see [Security](security.md).

### Where are the logs?

- **Locally:** traces, logs and metrics are in the Aspire Dashboard (URL printed when the AppHost starts).
- **Production:** set `OTEL_EXPORTER_OTLP_ENDPOINT` to send logs to your collector (Grafana, Datadog and others). See [Before You Ship: Logging](before-you-ship.md#logging).

### How do I reset everything?

Stopping the AppHost (Ctrl+C) stops all containers. Data persists in named volumes (PostgreSQL and RustFS). To start fresh, remove them:

```bash
docker volume ls | grep <project-slug>
docker volume rm <volume-name>
```

---

## Still Stuck?

1. **Search [existing GitHub issues](https://github.com/fpindej/netrock/issues).** Someone may have hit the same problem.
2. **Ask in [Discord](https://discord.gg/5rHquRptSh).** The community and maintainers are active.
3. **Open a [new issue](https://github.com/fpindej/netrock/issues/new)** with your OS and Docker version, the full error message or log output, and steps to reproduce.

---

Back to the [README](../README.md) / [docs index](../README.md#documentation).
