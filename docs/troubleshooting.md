# Troubleshooting & FAQ

> Back to [README](../README.md) · Related: [Development](development.md) · [Security](security.md) · [Architecture](architecture.md)

## Contents

- [Quick Diagnostics](#quick-diagnostics)
- [Prerequisites & Versions](#prerequisites--versions)
- [Init Script](#init-script)
- [Aspire (Local Development)](#aspire-local-development)
- [Backend Development](#backend-development)
- [Frontend Development](#frontend-development)
- [Authentication & Authorization](#authentication--authorization)
- [CI/CD](#cicd)
- [Production Deployment](#production-deployment)
- [General FAQ](#general-faq)
- [Still Stuck?](#still-stuck)

---

## Quick Diagnostics

```bash
# API health (local API port = base port + 2, default 13002; 8080 inside the container)
curl http://localhost:13002/health/live

# Toolchain versions
dotnet --version
node --version
pnpm --version
docker compose version
```

---

## Prerequisites & Versions

| Tool | Required | Check |
|---|---|---|
| .NET SDK | 10.0+ (pinned in `global.json`) | `dotnet --version` |
| Node.js | 24+ | `node --version` |
| pnpm | 10.x (managed via corepack) | `pnpm --version` |
| Docker | Recent with Compose V2 | `docker compose version` |
| Git | Any recent version | `git --version` |

If pnpm is not found, enable corepack first:

```bash
corepack enable
pnpm --version
```

---

## Init Script

### Permission denied running `init.sh`

**Cause:** The script doesn't have execute permission.

**Fix:**

```bash
chmod +x init.sh
./init.sh
```

### PowerShell execution policy blocks `init.ps1` (Windows)

**Cause:** Windows defaults to a `Restricted` execution policy that prevents running `.ps1` scripts.

**Fix:** Run one of:

```powershell
# Option 1: Bypass for this session only
Set-ExecutionPolicy -Scope Process Bypass
.\init.ps1

# Option 2: Bypass inline
pwsh -ExecutionPolicy Bypass -File init.ps1
```

### `init.ps1 is not digitally signed` after downloading a ZIP (Windows)

**Cause:** Files extracted from a downloaded ZIP carry the Mark of the Web, so `RemoteSigned` refuses to run them even when the execution policy is otherwise fine. Cloning with git does not set this mark.

**Fix:**

```powershell
Unblock-File .\init.ps1
.\init.ps1
```

### `init.ps1` seems to hang at the options checklist

**Cause:** The checklist needs a real console to read single keypresses. When input is piped or redirected (CI, `echo | .\init.ps1`, some remoting hosts), it cannot be shown.

**Fix:** The script detects this and falls back to the default options. To choose options explicitly in a non-interactive run, pass the flags instead:

```powershell
.\init.ps1 -Name MyApi -Yes -NoBuild -NoAspire
```

### Name validation fails (`must be PascalCase`)

**Cause:** The project name must match `^[A-Z][a-zA-Z0-9]*$` - start with an uppercase letter, alphanumeric only. No hyphens, underscores, or spaces.

**Valid:** `MyAwesomeApi`, `TodoApp`, `WebApi`
**Invalid:** `my-app`, `todo_app`, `123App`

### Port conflict during init (`EADDRINUSE` / `address already in use`)

**Cause:** The base port (default `13000`) or one of its offsets is already in use. The init script allocates ports across the full range:

| Offset | Service |
|---|---|
| +0 | Frontend |
| +2 | API |
| +3 | pgAdmin |
| +4 | PostgreSQL |
| +5 | RustFS (S3 API) |
| +6 | RustFS Console |
| +7 | MailPit SMTP |
| +8 | MailPit HTTP |

**Fix:** Check what's using the port and pick a different base:

```bash
lsof -i :13000           # macOS / Linux
netstat -ano | findstr :13000   # Windows
```

### `dotnet-ef` not found

**Cause:** The EF Core CLI tool isn't installed or restored.

**Fix:**

```bash
dotnet tool restore
```

This restores tools declared in `.config/dotnet-tools.json`, including `dotnet-ef`.

---

## Aspire (Local Development)

### Docker is not running

**Cause:** Aspire uses Docker to run infrastructure containers (PostgreSQL, RustFS). Docker Desktop must be running.

**Fix:**

```bash
docker info    # Must succeed - if not, start Docker Desktop
```

### Port already in use

**Cause:** Another process (or another Aspire project) is bound to the same frontend or API port. Ports are configured during `init` (default base port: 13000).

**Fix:**

```bash
lsof -i :<port>              # macOS / Linux
netstat -ano | findstr :<port>   # Windows
```

Kill the conflicting process, stop the other Aspire run, or re-init with a different base port.

### First AppHost build is slow or fails with `ASPIRE009`

**Cause:** Since Aspire 17, `dotnet run --project src/backend/MyProject.AppHost` hands off to the Aspire CLI (`aspire run`) through `dnx`, pinned to the `Aspire.Hosting.AppHost` version. The first build on a machine provisions the matching CLI bundle (orchestrator and dashboard, a few hundred MB) into `~/.aspire`. This needs network access to nuget.org and takes a while; if it does not finish within 120 seconds, the build fails with `ASPIRE009`.

**Fix:** Provision the bundle manually, then build again (use the `Aspire.Hosting.AppHost` version from `src/backend/Directory.Packages.props`):

```bash
dotnet dnx --yes aspire.cli@<aspire-version> -- setup
```

To run the AppHost as a plain `dotnet run` process instead of handing off to the Aspire CLI, set `ASPIRE_SUPPRESS_CLI_RUN_HOOK=1`. This only changes how the AppHost is launched; the build still needs the bundle.

### Dashboard not showing traces

**Cause:** The API must be running under Aspire for OTEL traces to flow. If you started the API standalone (e.g., `dotnet run` from WebApi), no `OTEL_EXPORTER_OTLP_ENDPOINT` is set, so traces aren't exported.

**Fix:** Always start via the AppHost:

```bash
dotnet run --project src/backend/MyProject.AppHost
```

### Database connection fails under Aspire

**Cause:** Aspire injects `ConnectionStrings:Database` via environment variables, which take precedence over `appsettings.Development.json`. If the API connects to the wrong database, verify the Aspire-injected connection string is correct (check the Aspire Dashboard environment tab for the `api` resource).

**Fix:** The `appsettings.Development.json` has standalone defaults (localhost:5432) for running without Aspire. When running under Aspire, these are overridden automatically. If you see connection issues, check that the `db` resource in `MyProject.AppHost/Program.cs` is healthy and that no conflicting `ConnectionStrings__Database` environment variable is set in your shell.

### Old MinIO storage volume left behind after upgrading

**Cause:** Older versions of this template ran MinIO for local file storage and kept its data in the `<project-slug>-storage-data` volume. RustFS uses a separate `<project-slug>-rustfs-data` volume, so the old one is no longer used (its files, such as avatars, are not migrated).

**Fix:** Remove the unused volume to free disk space:

```bash
docker volume rm <project-slug>-storage-data
```

### Storage bucket not created

**Cause:** The API creates the bucket itself the first time it touches storage: on the first S3 health check (`/health` or `/health/ready`) or the first upload (`S3FileStorageService`), whichever comes first. Until then it does not exist. If it is still missing after that, the storage service didn't initialize properly or the bucket name doesn't match configuration.

**Fix:** Check the `api` resource logs in the Aspire Dashboard for file storage errors, then open the RustFS Console from the Dashboard - look for the `storage` resource and click its `console` endpoint link (log in with the `storage-user` / `storage-password` AppHost parameters).

---

## Backend Development

### `dotnet build` fails after pulling (`NU1xxx` / restore errors)

**Cause:** NuGet packages need to be restored after dependency changes.

**Fix:**

```bash
dotnet restore src/backend/MyProject.slnx
dotnet build src/backend/MyProject.slnx
```

### Tests fail with "connection refused"

**Cause:** No Docker containers are needed for tests. Both component tests and API integration tests use EF Core's InMemory database provider - each test gets a fresh GUID-named database. Caching and Hangfire are disabled via `appsettings.Testing.json`.

If you see "connection refused," something is incorrectly trying to reach PostgreSQL - usually a misconfigured test fixture or a service that was not replaced by the test infrastructure.

**Fix:** Verify you're running the correct test project and that `CustomWebApplicationFactory` (API tests) or `TestDbContextFactory` (component tests) is properly configured.

### EF Core model changes not reflected

**Cause:** In Development mode, the API calls `Database.Migrate()` on startup to apply pending migrations. If you changed an entity but didn't create a migration, the database schema won't match your model.

> If your deployment manages the schema externally (e.g., SQL scripts or a separate migration tool), this entry may not apply. See [Development - Database Migrations](development.md#database-migrations) for the full workflow.

**Fix:**

```bash
dotnet ef migrations add <MigrationName> \
 --project src/backend/MyProject.Infrastructure \
 --startup-project src/backend/MyProject.WebApi \
 --output-dir Persistence/Migrations
```

Restart the API - the migration applies automatically on startup.

### "Cannot access a disposed context" (`ObjectDisposedException`)

**Cause:** A missing `await` on an async EF Core call. The `DbContext` gets disposed before the query completes.

**Fix:** Ensure every EF Core call (`ToListAsync`, `FirstOrDefaultAsync`, `SaveChangesAsync`, etc.) is properly `await`-ed. Check for fire-and-forget patterns or missing `async` on method signatures.

### `TimeProvider` not injected

**Cause:** The application registers `TimeProvider.System` as a singleton. If your service constructor takes `TimeProvider`, DI resolves it automatically.

**Fix:**

- In application code: inject `TimeProvider` via constructor - it's already registered
- In tests: use `FakeTimeProvider` from `Microsoft.Extensions.Time.Testing`:
  ```csharp
  var timeProvider = new FakeTimeProvider(
      new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
  ```
- Never use `DateTime.UtcNow` or `DateTimeOffset.UtcNow` directly - always go through the injected `TimeProvider`

---

## Frontend Development

### `pnpm install` fails or produces a different lockfile

**Cause:** The project pins pnpm via corepack (`packageManager` field in `package.json`). Using a system-installed pnpm or a different version causes lockfile conflicts. CI uses `--frozen-lockfile` and will reject mismatches.

**Fix:**

```bash
corepack enable
pnpm install
```

### `Cannot find module '$lib/paraglide/messages'`

**Cause:** Paraglide JS generates its output into `src/lib/paraglide/` (gitignored), so a fresh clone does not have it. `pnpm run dev`, `pnpm run build` and `pnpm run test` generate it through the Vite plugin, and `pnpm run check` compiles it before running `svelte-check`. The error shows up when `svelte-check` or an editor runs before any of these.

**Fix:** Run the check script, which must finish with 0 errors:

```bash
cd src/frontend
pnpm run check
```

If it still reports Paraglide errors, the compile itself failed: see the next entry.

### `m.xxx is not a function` or every message is missing

**Cause:** Paraglide compiled without its inlang plugins, so it found no messages. The plugins (`@inlang/plugin-message-format`, `@inlang/plugin-m-function-matcher`) are pinned devDependencies, and `project.inlang/settings.json` loads them from `./node_modules/`, so no network access is needed. When `node_modules` is missing or was installed with `--prod`, the plugin files are not there.

**Fix:** Install all dependencies and recompile:

```bash
cd src/frontend
pnpm install
pnpm exec paraglide-js compile --project ./project.inlang --outdir ./src/lib/paraglide
```

Keep `modules` in `settings.json` pointing at `./node_modules/...` paths. A URL there makes every build depend on that host being reachable. `src/inlang-settings.test.ts` fails if a module is a URL or is not a devDependency.

Only `@inlang/plugin-message-format` is needed to compile messages; `@inlang/plugin-m-function-matcher` serves the Sherlock IDE extension (it finds `m.xxx()` calls). It is kept for editor support, at the cost of extra dev-only packages in the lockfile (the SDK loads only its self-contained `dist/index.js`).

### `v1.d.ts` is out of date

**Cause:** The API types file (`src/lib/api/v1.d.ts`) is generated from the running API's OpenAPI spec. When backend endpoints or DTOs change, it needs regeneration.

**Fix:**

1. Make sure the API is running (via Aspire or locally)
2. Run:
   ```bash
   cd src/frontend
   pnpm run api:generate
   ```

This fetches `http://localhost:<API_PORT>/openapi/v1.json` and regenerates the types file. Never hand-edit `v1.d.ts`.

Without a running API (or in the un-initialized template), run `bash .claude/skills/gen-types/scripts/generate.sh` from the repo root instead: it exports the spec through the API test host and produces the same file.

### `pnpm run api:generate` fails (`fetch failed` / `ECONNREFUSED`)

**Cause:** The script fetches the OpenAPI spec from the running API. If the API isn't running or the port is wrong, the fetch fails.

**Fix:**

1. Start the API via Aspire (`dotnet run --project src/backend/MyProject.AppHost`) or locally from your IDE
2. Verify the API is responding:
   ```bash
   curl http://localhost:<API_PORT>/openapi/v1.json
   ```
3. If the port doesn't match, check the `api:generate` script in `src/frontend/package.json` and update the port

### Frontend can't find API when running locally (outside Docker)

**Cause:** `src/frontend/.env.local` is created by the init script and is gitignored. If you cloned an already-initialized repo, this file won't exist. It contains `API_URL` and `TURNSTILE_SITE_KEY`.

**Fix:**

```bash
cp src/frontend/.env.example src/frontend/.env.local
```

Then edit `.env.local` to set the correct API port.

### Styles not applying (Tailwind / logical CSS)

**Cause:** The project uses Tailwind CSS 4 with logical CSS properties. Physical directional classes (`ml-*`, `mr-*`, `pl-*`, `pr-*`) are not allowed.

**Fix:** Use logical equivalents:

- `ms-*` / `me-*` instead of `ml-*` / `mr-*` (margin)
- `ps-*` / `pe-*` instead of `pl-*` / `pr-*` (padding)

Run `pnpm run lint` to catch violations. See `.claude/rules/frontend.md` for the full style rules.

### i18n key not found

**Cause:** Translation keys must exist in all locale files.

**Fix:** Add the key to the correct feature file in every locale directory under `src/frontend/src/messages/`:

```
src/frontend/src/messages/{locale}/{feature}.json
```

Files are split per feature: `core`, `dashboard`, `auth`, `admin`, `jobs`, `audit`, `2fa`, `oauth`, `avatars`. Configured locales and the base locale are defined in `project.inlang/settings.json`.

---

## Authentication & Authorization

### 401 after logging in successfully

**Cause:** The auth system uses HttpOnly JWT cookies. If the cookie isn't being set, common causes are:

- **Wrong domain / origin** - the API and frontend must share the same origin or be properly proxied through the BFF
- **SameSite / Secure flags** - cookies use `SameSite=None` + `Secure=true` for cross-origin support. In production, this requires HTTPS
- **CORS misconfiguration** - the API has a CORS startup guard; check the allowed origins

**Fix:** Open browser DevTools → Network tab. Inspect the login response headers - look for `Set-Cookie`. If the cookie is present but not being sent on subsequent requests, check the `Domain`, `Path`, `SameSite`, and `Secure` attributes.

### Token refresh loops / unexpected redirect to login

**Cause:** The frontend auth middleware intercepts 401 responses and attempts a single token refresh (`POST /api/auth/refresh`). Key behaviors:

- Only the authentication challenge triggers a refresh - a 401 whose ProblemDetails `code` is `auth_not_authenticated` (or any 401 on a `HEAD` request, which cannot carry a body). Business 401s such as wrong password or wrong 2FA code pass through untouched
- Concurrent 401s share a single refresh attempt (deduplicated)
- After a successful refresh, the original request is replayed **once** for every method (`GET`, `HEAD`, `POST`, `PUT`, `PATCH`, `DELETE`, ...). This is safe because the challenge 401 is returned before the endpoint runs. If the replay also returns 401, that 401 propagates to the caller
- The replay is built from a pristine copy of the request taken before it was sent, so bodies (including multipart uploads) are preserved and, during SSR, SvelteKit attaches the refreshed cookies instead of the stale ones
- If the refresh itself fails, the user is redirected to `/login`

**Fix:** If you're seeing unexpected login redirects:

1. Check the refresh token cookie - it may have expired or been invalidated by reuse detection
2. If a request still fails with 401 right after a successful refresh, check that the backend challenge still emits the `auth_not_authenticated` code - the middleware only refreshes on that code
3. Check the API logs for refresh token reuse detection warnings - this indicates a potential security event
4. Concurrent refreshes of the same token (several tabs, or SSR and the browser refreshing at once) are absorbed by the reuse grace period (`Authentication:Jwt:RefreshToken:ReuseGracePeriod`, default 30 seconds). If users are logged out on every device after opening several tabs, check that it has not been set to `0`

### Permission changes not taking effect

**Cause:** Permissions travel in the JWT access token. Changing a user's roles or a role's permissions rotates the affected users' security stamps, and every request compares the token's stamp with the current one: the old access token gets a 401 (`auth_not_authenticated`), the client refreshes it, and the new token carries the new permissions. The bundled frontend refreshes silently. Each API process caches the current stamp for up to 5 minutes, and only the process that made the change evicts its entry.

**Fix:**

1. With several API instances, allow up to 5 minutes for the other instances to pick up the change
2. In a custom client, refresh the access token when a request fails with `auth_not_authenticated`
3. A platform permission (`jobs.*`, `oauth_providers.*`) never takes effect on a tenant role: the API rejects it and the role editor hides it. Only the Superuser, the platform operator, holds platform permissions. Startup revokes one that a tenant role still stores: for each such role, look for a `SystemRevokePlatformPermissions` row in the `audit.AuditEvents` table (no endpoint returns it) and a Warning in the API logs, on the console and in OpenTelemetry (see [Multitenancy](multitenancy.md#database-and-first-start))

See [Security](security.md) for the full auth architecture.

---

## CI/CD

### Jobs are skipped

**Cause:** The CI pipeline uses [`dorny/paths-filter`](https://github.com/dorny/paths-filter) to detect which files changed:

| Job | Triggered by changes in |
|---|---|
| Backend | `src/backend/**`, `global.json` |
| Frontend | `src/frontend/**`, `AuditActions.cs`, `AppPermissions.cs` (the frontend tests check every audit action has a label and every admin page's scope matches its permission's) |
| Docker | Dockerfiles, `.csproj`, `package.json`, `pnpm-lock.yaml` |

If your changes don't match these paths, the corresponding jobs won't run.

**Fix:** This is expected behavior - it keeps CI fast. If you need to force a run, push a trivial change to a matched path or re-run the workflow manually from GitHub Actions.

### Docker build fails in CI

**Cause:** Dockerfile paths or build contexts may not match what `docker.yml` expects.

**Fix:** Verify that your Dockerfile is in the expected location (`src/backend/MyProject.WebApi/Dockerfile` or `src/frontend/Dockerfile`) and that the build context matches the workflow configuration in `.github/workflows/docker.yml`.

### Coverage report not posted on PR

**Cause:** The coverage reporting action version may be incompatible or the required permissions are missing.

**Fix:** Check the GitHub Actions logs for the specific step. Verify the action version in `.github/workflows/ci.yml` and ensure the workflow has `pull-requests: write` permission.

---

## Production Deployment

### SvelteKit CSRF errors in production (`403 Cross-site POST form submissions are forbidden`)

**Cause:** SvelteKit requires the `ORIGIN` environment variable when running behind a TLS-terminating reverse proxy. Without it, form submissions and non-GET requests are rejected.

**Fix:** Set the `ORIGIN` environment variable on the frontend container:

```env
ORIGIN=https://your-domain.com
```

If you have multiple origins (e.g., `www` and apex domain), use `ALLOWED_ORIGINS` for the extras.

### Required production environment variables

These must be set on the API container before it will start correctly:

| Variable | Purpose |
|---|---|
| `ConnectionStrings__Database` | PostgreSQL connection string |
| `Authentication__Jwt__Key` | Minimum 64 characters - generate with `openssl rand -base64 64` |
| `Cors__AllowedOrigins__0` | Production domain (e.g., `https://your-domain.com`) |
| `ASPNETCORE_ENVIRONMENT` | Must be `Production` |

See `appsettings.json` for the full configuration structure and [Before You Ship](before-you-ship.md) for the production checklist.

---

## General FAQ

### Which user should I log in as?

A single Superuser is seeded with credentials you provided during `init.sh` / `init.ps1` (defaults: `superuser@test.com` / `Superuser123!`). Configured in `appsettings.Development.json` under `Seed:Users`. You can add more seed users there if needed.

Use the Superuser for full access. It is the platform operator: the only role that sees the Platform section of the admin panel (background jobs, OAuth providers), while an Admin sees only Administration (users, roles). The API never assigns the Superuser role, so add another operator through `Seed:Users`. Create additional users with lower roles to test authorization guards.

### Where are the logs?

- **Aspire Dashboard:** Traces, logs, and metrics are all visible in the Aspire Dashboard (URL shown in console when starting the AppHost)
- **Production:** Set `OTEL_EXPORTER_OTLP_ENDPOINT` to route logs to your collector (Grafana, Datadog, etc.)

### How do I reset everything?

Stop the Aspire AppHost (Ctrl+C) - all containers stop and system resources are freed. Data persists in named Docker volumes (PostgreSQL and RustFS). To wipe everything and start fresh, remove the volumes:

```bash
docker volume ls | grep <project-slug>
docker volume rm <volume-name>
```

---

## Still Stuck?

If this guide didn't solve your problem:

1. **Search [existing GitHub issues](https://github.com/fpindej/netrock/issues)** - someone may have hit the same problem
2. **Ask in [Discord](https://discord.gg/5rHquRptSh)** - the community and maintainers are active
3. **Open a [new issue](https://github.com/fpindej/netrock/issues/new)** - include:
  - Your OS and Docker version
  - The full error message or log output
  - Steps to reproduce
