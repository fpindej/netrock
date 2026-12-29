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
| `node --version` | 26 or later. |
| `pnpm --version` | 10.x. If `pnpm` is not found, run `npm install -g corepack && corepack enable` (Node 25+ no longer bundles corepack). |

---

## Aspire and Local Services

[Docker](#docker-is-not-running) / [Port in use](#port-already-in-use) / [ASPIRE009](#first-apphost-build-is-slow-or-fails-with-aspire009) / [Database connection](#database-connection-fails-under-aspire) / [No traces](#dashboard-not-showing-traces) / [Storage bucket](#storage-bucket-not-created) / [Old MinIO volume](#old-minio-storage-volume-left-behind-after-upgrading)

### Docker is not running

**Cause:** Aspire runs PostgreSQL, RustFS, pgAdmin and MailPit as containers. **Fix:** start Docker, then check that `docker info` succeeds.

### Port already in use

The message contains `port is already allocated`, `address already in use` or `EADDRINUSE`.

**Cause:** another process, or another Aspire project, holds one of the ports derived from the base port (base to base + 10): `Ports` in `src/backend/MyProject.AppHost/appsettings.json` and the Aspire Dashboard, OTLP and resource service ports in `src/backend/MyProject.AppHost/Properties/launchSettings.json`, all set at initialization ([full map](development.md#services-and-ports)). **Fix:** stop the other process or Aspire run:

```bash
lsof -i :13000                   # macOS / Linux
netstat -ano | findstr :13000    # Windows
```

To move the whole stack to another base port, change `Ports` in the AppHost `appsettings.json` and the Aspire ports (base + 1, + 9 and + 10, in both profiles) in the AppHost `Properties/launchSettings.json`; the frontend, API and Aspire dashboard ports also appear in `README.md`, and the frontend and API ports in `src/backend/MyProject.WebApi/appsettings.Development.json`, `src/frontend/.env.example` and `src/frontend/src/lib/config/server.ts`.

### First AppHost build is slow or fails with `ASPIRE009`

**Cause:** `dotnet run --project src/backend/MyProject.AppHost` hands off to the Aspire CLI (`aspire run`) through `dnx`, pinned to the `Aspire.Hosting.AppHost` version. The first build on a machine provisions the CLI bundle from nuget.org; if that takes longer than 120 seconds, the build fails with `ASPIRE009`.

**Fix:** provision the bundle manually with the `Aspire.Hosting.AppHost` version from `src/backend/Directory.Packages.props`, then build again:

```bash
dotnet dnx --yes aspire.cli@<aspire-version> -- setup
```

`ASPIRE_SUPPRESS_CLI_RUN_HOOK=1` runs the AppHost as a plain `dotnet run` process instead; the build still needs the bundle.

### Database connection fails under Aspire

The PostgreSQL (base + 4), RustFS (base + 5) and MailPit SMTP (base + 7) ports are also in `appsettings.Development.json`.

**Cause:** under the AppHost, the injected `ConnectionStrings__Database` overrides `appsettings.Development.json`. An API started on its own uses that file, whose defaults point at the containers the AppHost runs (PostgreSQL on base port + 4), so it fails while the AppHost is stopped. **Fix:**

1. Unset `ConnectionStrings__Database` in your shell.
2. Start the AppHost first. To run the API project on its own next to it, see [Running a second API instance](development.md#running-a-second-api-instance).
3. In the Aspire Dashboard, check that `db` is healthy and see the injected value in the `api` resource's environment tab.

### Dashboard not showing traces

**Cause:** only the AppHost sets `OTEL_EXPORTER_OTLP_ENDPOINT`, so a standalone API run exports nothing. **Fix:** start with `dotnet run --project src/backend/MyProject.AppHost`.

### Storage bucket not created

**Cause:** the API creates the bucket on the first S3 health check (`/health` or `/health/ready`) or the first upload, whichever comes first. If it is still missing after that, storage did not initialize or the bucket name does not match the configuration. **Fix:** check the `api` logs in the Aspire Dashboard for file storage errors, then open the RustFS Console from the `storage` resource's `console` endpoint (sign in with the `storage-user` / `storage-password` AppHost parameters).

### Old MinIO storage volume left behind after upgrading

Only for projects created before the switch from MinIO to RustFS.

<details>
<summary>Cause and fix</summary>

MinIO kept its data in `<project-slug>-storage-data`; new installations use `<project-slug>-<installation-id>-rustfs-data`, and old files such as avatars are not migrated. Remove the unused volume:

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

Add a [migration](development.md#database-migrations) for the model change, then restart the AppHost. Inspect `prepare-database` in the Aspire dashboard. Restarting the API alone cannot apply a migration.

### Database preparation failed

Check the owner connection and the runtime role name. The API requires a separate restricted login. A role left by an unrelated deployment, inaccurate migration history or unexpected privileges can stop startup. Keep the application offline while you investigate the [preparation steps](before-you-ship.md#database-preparation). Keep the original data volume and backup intact.

### Cannot access a disposed context

The message contains `Cannot access a disposed context` (`ObjectDisposedException`).

**Cause:** a missing `await` on an async EF Core call, so the `DbContext` is disposed before the query completes. **Fix:** `await` every EF Core call (`ToListAsync`, `FirstOrDefaultAsync`, `SaveChangesAsync` and so on), and look for fire-and-forget calls or methods missing `async`.

### Tests fail with "connection refused"

**Cause:** tests need no containers: Component and API tests use the EF Core InMemory provider, and `appsettings.Testing.json` turns off caching and Hangfire. Something still reaches for PostgreSQL, usually a fixture or a service the test infrastructure did not replace. **Fix:** check that you run the right test project and that `CustomWebApplicationFactory` (API tests) or `TestDbContextFactory` (Component tests) is set up correctly.

---

## Frontend

[Lockfile](#pnpm-install-fails-or-produces-a-different-lockfile) / [Paraglide module](#paraglide-messages-module-not-found) / [`m.xxx`](#mxxx-is-not-a-function-or-every-message-is-missing) / [i18n key](#i18n-key-not-found) / [`v1.d.ts`](#v1dts-is-out-of-date) / [`api:generate`](#pnpm-run-apigenerate-fails) / [Proxy 502/503](#frontend-cannot-reach-the-api-with-standalone-pnpm-dev)

### `pnpm install` fails or produces a different lockfile

**Cause:** the project pins pnpm through corepack (`packageManager` in `package.json`); another pnpm version changes the lockfile, and CI installs with `--frozen-lockfile`. **Fix:**

```bash
cd src/frontend
npm install -g corepack   # Node 25+ no longer bundles corepack
corepack enable
pnpm install
```

If `npm install -g corepack` fails with `EEXIST` for `pnpm`, an npm-installed pnpm owns that link; run `npm uninstall -g pnpm` first, then retry.

### Paraglide messages module not found

`Cannot find module '#lib/paraglide/messages' or its corresponding type declarations.`

**Cause:** Paraglide generates `src/lib/paraglide/` (gitignored), so a fresh clone does not have it. `pnpm run dev`, `pnpm run build` and `pnpm run test` generate it through the Vite plugin, and `pnpm run check` compiles it before `svelte-check`. The error appears when `svelte-check` or an editor runs before any of these. **Fix:** run the check script, which must finish with 0 errors:

```bash
cd src/frontend
pnpm run check
```

If it still reports Paraglide errors, the compile itself failed: see the next entry.

### `m.xxx is not a function` or every message is missing

`TypeError: m.xxx is not a function`

**Cause:** Paraglide compiled without its inlang plugins, so it found no messages. `project.inlang/settings.json` loads the plugins (pinned devDependencies) from `./node_modules/`, so they are missing when `node_modules` is missing or was installed with `--prod`. **Fix:** run `pnpm install` in `src/frontend`, then `pnpm run check`.

Keep `modules` in `settings.json` pointing at `./node_modules/...` paths. `src/inlang-settings.test.ts` fails if a module is a URL or is not a devDependency.

### i18n key not found

**Cause:** the key is missing from a locale. **Fix:** add it to the matching feature file (`core`, `dashboard`, `auth`, `admin`, `jobs`, `audit`, `2fa`, `oauth`, `avatars`) in every locale: `src/frontend/src/messages/{locale}/{feature}.json`. Locales are set in `project.inlang/settings.json`.

### `v1.d.ts` is out of date

The message contains `Property 'xxx' does not exist on type` after a backend DTO or endpoint change.

**Cause:** `v1.d.ts` is generated from the API's OpenAPI spec and was not regenerated. The `API types` CI job fails for the same reason. **Fix:** run `cd src/frontend && pnpm run api:generate` and commit the result ([Frontend API Types](development.md#frontend-api-types)). Never hand-edit `v1.d.ts`.

### `pnpm run api:generate` fails

The script builds the API test project and exports the OpenAPI spec from its in-process host. It does not need a running API, database or Docker.

- **`could not start dotnet`:** the .NET SDK is missing or not on `PATH`. Install the version in `global.json`.
- **Build or test errors:** the backend does not compile, or the API test host fails to start (for example a required options section missing from `appsettings.Testing.json`). Fix the error printed above the message.
- **`wrote no document`:** `OpenApiDocumentExportTests` was renamed, removed or skipped.
- **`openapi-typescript` not found:** run `pnpm install` in `src/frontend`.

### Frontend cannot reach the API with standalone `pnpm dev`

`/api` calls return `502` or `503`.

**Cause:** the SvelteKit proxy forwards `/api/*` to `API_URL` and cannot reach it. **Fix:** under Aspire, the AppHost injects `API_URL` and Cloudflare's always-pass Turnstile test key (`TURNSTILE_SITE_KEY`), so no env file is needed: check the `api` resource and its logs. With standalone `pnpm dev`, start the API too; `pnpm dev` does not start it. Both variables then come from `src/frontend/.env.local`, which is gitignored and not created for you. Create it with `cp src/frontend/.env.example src/frontend/.env.local`; `.env.example` already points `API_URL` at your API port. If you changed the API port, update `API_URL` there.

---

## Auth and Sessions

### Safari stays on the local sign-in page

Some browsers reject secure session cookies on plain HTTP, even on localhost. Leave the local frontend running and start the optional HTTPS listener from the repository root in another terminal. Use your actual HTTP frontend port.

```sh
dotnet dev-certs https --check --trust
dotnet run --file src/frontend/scripts/localhost-https.cs -- 13000
```

If the first command reports no trusted development certificate, run `dotnet dev-certs https --trust` before starting the listener. Open the printed HTTPS address (frontend port plus 13, here `https://localhost:13013/login`) and use it throughout the session. Stop the listener with Ctrl+C. This only forwards local browser traffic to the running frontend. It leaves generated email links and OAuth redirect settings unchanged.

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

The API checks the live session and resolves permissions from the database. A platform role change can invalidate the security stamp. Workspace changes require the client to reload the current membership and permissions.

1. Check that every API instance runs the updated validator and reads from the same primary database. Drain old instances that can still cache stamps (see [Before You Ship](before-you-ship.md#running-more-than-one-api-instance)).
2. In a custom client, refresh the access token on `auth_not_authenticated`.
3. Check platform grants on platform roles and workspace grants on the current membership. Verify `GET /api/v1/t/{tenantId}/authority` with that account. A platform operator has no implicit workspace grants.

---

## CI

### Jobs are skipped

**Cause:** a job runs only when its paths changed (`ci.yml` uses [`dorny/paths-filter`](https://github.com/dorny/paths-filter); the image build is a separate `docker.yml`). CodeQL has no path filter and is skipped only in [private repositories that have not opted in](#codeql-is-skipped-or-cannot-upload). **Fix:** expected. To force a run, push a change to a matched path or re-run the workflow.

| Job | Workflow | Runs when these change |
|---|---|---|
| Backend | `ci.yml` | `src/backend/**`, `global.json`, `ci.yml` |
| Frontend | `ci.yml` | `src/frontend/**`, `ci.yml`, `AuditActions.cs`, `AppPermissions.cs`, `ErrorMessages.cs` (the frontend tests check every audit action has a label, every admin page's scope matches its permission's and every error code has a translation) |
| API types | `ci.yml` | Anything that runs the Backend or Frontend job |
| Docker | `docker.yml` | Dockerfiles, backend `.csproj` files, `src/backend/Directory.Packages.props`, `src/frontend/package.json`, `src/frontend/pnpm-lock.yaml` |
| CodeQL | `codeql.yml` | Anything: every pull request and push to `master`, plus weekly |

### Dependency audit fails

The required `CI passed` check fails when either audit reports a high or critical advisory. The backend checks direct and transitive NuGet packages, including test projects. The frontend checks the entire lockfile because the app bundles some packages listed under `devDependencies`.

Each audit runs with its area’s CI job. A newly published advisory can therefore block an unrelated change. If the registry is unavailable or NuGet reports missing audit data (`NU1900` or `NU1905`), check the feed configuration and retry once the service recovers.

Run the checks from the repository root.

```bash
dotnet restore src/backend/MyProject.slnx --force -p:NuGetAudit=true -p:NuGetAuditMode=all "-warnaserror:NU1900;NU1903;NU1904;NU1905"
(cd src/frontend && pnpm audit --audit-level high)
```

Update the affected package or the dependency that brings it in. If an advisory does not apply, document why and when to revisit it in the PR. Scope any exception to that advisory.

- For NuGet, add `<NuGetAuditSuppress Include="https://github.com/advisories/GHSA-..." />` to an `ItemGroup` in the affected project.
- For pnpm, add the GHSA ID to `pnpm.auditConfig.ignoreGhsas` in `src/frontend/package.json`.

### CodeQL is skipped or cannot upload

Results appear under **Security > Code scanning** and as a check on pull requests. CodeQL is not part of `CI passed`, so findings do not block a merge unless you add a code scanning rule to a branch ruleset.

| Situation | What to do |
|---|---|
| Private or internal repository, job skipped | Expected: code scanning there needs an organization with GitHub Code Security. Enable it for the repository, then add an Actions repository variable `CODEQL_ENABLED` set to `true`. |
| `Code Security must be enabled` or `is not enabled` | Enable GitHub Code Security, or remove `CODEQL_ENABLED`. |
| Workflow disabled or upload rejected after enabling CodeQL default setup | Default setup replaces this workflow. Use one: turn default setup off and re-enable the workflow in the **Actions** tab, or delete `codeql.yml`. |
| Fork has no runs | GitHub disables workflows in a new fork. Enable them in its **Actions** tab; the weekly schedule is enabled separately. |
| `Resource not accessible by integration` on `master` | Dependabot-triggered pushes get a read-only token. A re-run keeps it; the next push by a person or the weekly scan uploads results. |

CodeQL reads C# without building it, so source-generated code is not scanned, and it does not parse `.svelte` files. Component markup and scripts are not scanned; `.ts`, `.svelte.ts` and `.js` files are.

Pull requests from forks and Dependabot can upload results without a write token. Do not switch the trigger to `pull_request_target`.

Fix real findings. Dismiss a false positive in the alert, with a reason, instead of excluding the query or path.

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

**Cause:** for POST, PUT, PATCH and DELETE requests that are form-encoded, multipart, `text/plain` or have no body (no `Content-Type`), SvelteKit compares the `Origin` header with the origin it serves and rejects a mismatch or a missing `Origin` (avatar uploads are multipart; logout and the silent token refresh have no body). Without `ORIGIN`, adapter-node builds the origin it serves as `https://<Host header>`, so a proxy that rewrites `Host` (for example `proxy_pass http://frontend:3000`) or plain-http access (a local `docker run` on `http://localhost:3000`) does not match the browser's `Origin`. A browser on a second hostname (for example `www` when `ORIGIN` is the apex) is rejected too. **Fix:** set `ORIGIN=https://your-domain.com` on the frontend container (read at runtime by adapter-node 6.0.2 and later; this template pins `^6.0.7`). If one container serves several hostnames, set `PROTOCOL_HEADER=x-forwarded-proto` and `HOST_HEADER=x-forwarded-host` instead, and only behind a proxy that overwrites those headers. Otherwise redirect the extra hostnames to the one in `ORIGIN`. `ALLOWED_ORIGINS` does not help here: SvelteKit runs this check before the `/api` proxy sees the request. Do not set `paths.origin` in `vite.config.ts`: it is baked into the build and overrides `ORIGIN`. Do not set `csrf.trustedOrigins` to `['*']` either: it is the CSRF protection for cookie-authenticated requests.

### API proxy rejects cross-origin requests

A `403` ProblemDetails with `Cross-origin requests are not allowed`.

**Cause:** the SvelteKit `/api` proxy rejects state-changing requests whose `Origin` is neither the app's own nor in `ALLOWED_ORIGINS`. **Fix:** add the extra origins to `ALLOWED_ORIGINS` on the frontend container, comma-separated. This covers only requests with a JSON body: form, multipart, `text/plain` and bodiless requests (logout, token refresh) from another origin are rejected earlier by SvelteKit's CSRF check, which `ALLOWED_ORIGINS` does not relax. To serve the app on several hostnames (for example `www` next to the apex domain), redirect them to one canonical host or use `PROTOCOL_HEADER`/`HOST_HEADER` ([CSRF errors](#sveltekit-csrf-errors-in-production-403-cross-site-post-form-submissions-are-forbidden)).

---

## FAQ

### Which user should I log in as?

The Superuser seeded from `Seed:Users` in `appsettings.Development.json`, set at initialization (defaults: `superuser@test.com` / `Superuser123!`). It is for local development only. This account manages the platform. [Nominate a separate verified account](multitenancy.md#deployment-status) to test workspace ownership. Use another ordinary member to test local role grants.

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

1. **Search the project's issue tracker.** Someone may have hit the same problem.
2. **Open a new issue** with your OS and Docker version, the full error message or log output, and steps to reproduce.

---

Back to the [README](../README.md) / [docs index](../README.md#documentation).
