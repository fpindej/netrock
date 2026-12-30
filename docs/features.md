# Features

> **Covers:** a catalogue of everything this codebase already ships. **Read this if:** you are evaluating this codebase, or you are about to build something and want to check it does not exist yet (or find an implementation to copy).

**TL;DR**
- **Backend:** cookie sessions, 2FA, 10 OAuth providers, permissions with role levels, admin API, background jobs, email, file storage and an audit trail.
- **Frontend:** a SvelteKit reference client with auth pages, an admin UI, a command palette and i18n.
- **Infrastructure:** one-command local stack with Aspire, production Dockerfiles, CI and Dependabot.
- Each row links to the code to copy or the doc that explains it.

## Backend

| Feature | What you get | Where |
|---|---|---|
| **Clean Architecture** | Domain, Application, Infrastructure and WebApi layers. Architecture tests fail `dotnet test` on a broken dependency rule. | [Layers](architecture.md#layers) |
| **Authentication** | JWT in HttpOnly cookies, refresh token rotation with reuse detection, security stamp validation, remember me. | [Sign-in and Sessions](security.md#sign-in-and-sessions) |
| **Two-Factor Authentication** | TOTP with QR setup, 10 recovery codes, a challenge flow. Admins can disable it for locked-out users. | [Two-Factor Authentication](security.md#two-factor-authentication) |
| **OAuth / External Login** | 10 providers: Google, GitHub, Discord, Apple, Microsoft, Facebook, LinkedIn, GitLab, Slack, Twitch. Configured in the admin UI, no redeploy. | [External Login (OAuth)](security.md#external-login-oauth) |
| **Authorization and Role Levels** | Atomic permissions per role via `[RequirePermission]`. Roles ordered in levels, Superuser (the platform operator) on top. Custom roles. | [Authorization](security.md#authorization), [`AppPermissions.cs`](../src/backend/MyProject.Application/Identity/Constants/AppPermissions.cs) |
| **Rate Limiting** | Global limit plus registration, auth, sensitive, admin-mutation and assistant policies, partitioned by user or IP. | [Rate Limits](security.md#rate-limits) |
| **Validation** | FluentValidation and Data Annotations, flowing into the OpenAPI spec and generated TypeScript types. | Next to request DTOs in [`WebApi/Features`](../src/backend/MyProject.WebApi/Features) |
| **Caching** | In-process HybridCache with stampede protection; an EF Core interceptor invalidates user entries. | [`Infrastructure/Caching`](../src/backend/MyProject.Infrastructure/Caching) |
| **Database** | PostgreSQL with EF Core. `BaseEntity` gives entities you add soft delete, audit fields and a query filter. | [`BaseEntity.cs`](../src/backend/MyProject.Domain/Entities/BaseEntity.cs) |
| **Audit Trail** | Append-only events with JSONB metadata, a per-user admin view, a self activity log and a platform audit log filtered by actor, action, target and date range (`audit.view`). | [Data Protection & Audit](security.md#data-protection--audit), [`AuditActions.cs`](../src/backend/MyProject.Application/Features/Audit/AuditActions.cs) |
| **API Documentation** | OpenAPI spec and Scalar UI, with schema and camelCase query transformers and stable `{ControllerName}_{ActionName}` operationIds (for example `Auth_Login`). | [`Features/OpenApi`](../src/backend/MyProject.WebApi/Features/OpenApi) |
| **Error Handling** | `Result` for business logic; every error is ProblemDetails ([RFC 9457](https://www.rfc-editor.org/rfc/rfc9457)) with a stable `code`. | [`Result.cs`](../src/backend/MyProject.Shared/Result.cs) |
| **Logging** | Serilog bridged to OpenTelemetry. Request logs carry `ActorScope` and, for signed-in callers, `UserId`; recurring job logs carry `ActorScope` `system`. | [`Infrastructure/Logging`](../src/backend/MyProject.Infrastructure/Logging) |
| **Metrics** | OpenTelemetry counters for rejected sign-ins (password and two-factor), lockouts, refresh token reuse and recurring job runs, failures and durations, with PII-free tags. | [Metrics](security.md#metrics), [`Infrastructure/Telemetry`](../src/backend/MyProject.Infrastructure/Telemetry) |
| **Account Management** | Registration with CAPTCHA, email verification, password reset, profile and avatar, account deletion, connected OAuth accounts, password setup for OAuth-only users. | [`Features/Authentication`](../src/backend/MyProject.WebApi/Features/Authentication), [`Features/Users`](../src/backend/MyProject.WebApi/Features/Users) |
| **Admin Panel API** | Users, role assignment, custom roles, 2FA management. Per-role authority for the caller (can manage, lock reason, missing and grantable permissions, allowed rank range) and the caller's own rank. Moving a role relative to other roles (the server picks the rank and makes room). Per-user role-assignment view (rank relation, removable and assignable roles with lock reasons). Separate platform permissions for job controls, OAuth providers and assistant settings. | [`WebApi/Features/Admin`](../src/backend/MyProject.WebApi/Features/Admin) |
| **Help Assistant** | Optional streaming help through the official Anthropic and OpenAI .NET clients. Operators control availability, models and quotas. Workspace roles govern personal keys, encrypted chats and tiered models. Workspace policies can narrow deployment limits. | [Deployment](assistant.md), [Security](security.md#ai-help-assistant) |
| **Background Jobs** | Hangfire on PostgreSQL: recurring (`IRecurringJobDefinition`) and fire-and-forget jobs. The API reports how each job's latest run went, including a failed attempt with a retry pending. Trigger, pause, resume, remove and restore are audited. | [`Features/Jobs`](../src/backend/MyProject.Infrastructure/Features/Jobs) |
| **Email** | MailKit SMTP and Fluid (Liquid) templates: email verification, notice that the email already has an account, password reset (user and admin), invitation, admin 2FA disable, and account lock notices (failed sign-ins and admin lock). With jobs enabled, sends retry through Hangfire (up to 5 retries, 30 s to 1 h apart). | [`Email/Templates`](../src/backend/MyProject.Infrastructure/Features/Email/Templates) |
| **File Storage** | S3-compatible storage behind `IFileStorageService`: RustFS locally, any S3 provider in production. | [`IFileStorageService.cs`](../src/backend/MyProject.Application/Features/FileStorage/IFileStorageService.cs) |
| **PII Compliance** | The platform directory masks other accounts’ emails and phones without `platform.users.view_pii`. The workspace roster always masks confirmed addresses. | [PII Compliance](security.md#pii-compliance) |
| **Health Checks** | `/health`, `/health/ready` and `/health/live` endpoints. | [Monitoring](before-you-ship.md#monitoring) |
| **Search** | User search with pagination; the PostgreSQL trigram `similarity` function is registered for your queries. | [`StringExtensions.cs`](../src/backend/MyProject.Infrastructure/Persistence/Extensions/StringExtensions.cs) |
| **Testing** | Unit, Component, API integration and Architecture test projects. | [Testing](architecture.md#testing) |

## Frontend

| Feature | What you get | Where |
|---|---|---|
| **Svelte 5 Runes** | `$state`, `$derived` and `$effect`; no legacy stores, no `export let`. | [Frontend rules](../.claude/rules/frontend.md) |
| **Type-Safe API Client** | Types generated from the OpenAPI spec; a backend contract change breaks the build, not your users. | [`lib/api`](../src/frontend/src/lib/api) |
| **shadcn-svelte UI** | Components on bits-ui primitives, themed with CSS variables and Tailwind CSS 4. | [`components/ui`](../src/frontend/src/lib/components/ui) |
| **Command Palette** | Cmd+K / Ctrl+K navigation limited to pages you can access. Shift+? opens shortcut help. | [`CommandPalette.svelte`](../src/frontend/src/lib/components/layout/CommandPalette.svelte) |
| **OAuth Login** | Buttons for enabled providers, the redirect flow and connected accounts in settings. | [`components/oauth`](../src/frontend/src/lib/components/oauth) |
| **Two-Factor Authentication UI** | QR setup wizard, auto-submitting code input, copyable recovery codes, confirm before disabling. | [`components/settings`](../src/frontend/src/lib/components/settings) |
| **Automatic Token Refresh** | On 401 it refreshes and retries; concurrent requests share one refresh. | [`auth/middleware.ts`](../src/frontend/src/lib/auth/middleware.ts) |
| **BFF Proxy** | Server-side `/api/*` proxy: cookies, origin (CSRF) check, header allowlist, `X-Forwarded-For` and `X-Forwarded-Proto` set by the proxy (client values dropped). | [`routes/api/[...path]`](<../src/frontend/src/routes/api/[...path]/+server.ts>) |
| **i18n** | Paraglide JS with type-safe keys, SSR and Accept-Language detection. Per-feature message files. | [Adding a Locale](development.md#adding-a-locale) |
| **Security Headers** | CSP with nonces, X-Frame-Options, Referrer-Policy, Permissions-Policy; HSTS outside development. | [`vite.config.ts`](../src/frontend/vite.config.ts) (CSP), [`hooks.server.ts`](../src/frontend/src/hooks.server.ts) |
| **Permission Guards** | Route guards, a permission-filtered nav and conditional rendering. | [`utils/permissions.ts`](../src/frontend/src/lib/utils/permissions.ts) |
| **UX Polish** | Light, dark and system themes, mobile-first layout, 44px touch targets, skeletons, rate-limit cooldowns, toasts. | [`components/layout`](../src/frontend/src/lib/components/layout), [`components/ui`](../src/frontend/src/lib/components/ui), [`lib/state`](../src/frontend/src/lib/state) |
| **Workspaces** | Select by membership, accept offers on Home, manage local roles and members, transfer ownership and inspect workspace activity. | [Workspace guide](multitenancy.md) |
| **Admin UI** | Administration (users, roles) and Platform (jobs, OAuth providers, audit log, help assistant) sections, with PII masking, a per-user audit trail and a filterable audit log across all users. Roles show as ordered levels, not rank numbers, and custom roles move by choosing a place relative to other roles, or with a mouse by dragging onto a new level or a level to join. Role detail states the role's position in words, with a Move button and one read-only API rank. User detail assigns roles by level, showing how your highest role compares with the user's and why a locked role cannot be assigned. | [`components/admin`](../src/frontend/src/lib/components/admin) |
| **Help Assistant UI** | Open the panel within an authorized workspace. Expand it at `/t/{tenantId}/assistant`, remove the page label, stop or retry a question, and read plain-text answers with provider and model attribution. Operators can independently manage availability, approved connections, credentials and daily limits, and test the connection. | [`components/assistant`](../src/frontend/src/lib/components/assistant) |
| **Avatar Upload** | Drag-and-drop with crop and preview. The server caps the longest side at 512 px and stores WebP in S3. | [`components/profile`](../src/frontend/src/lib/components/profile) |
| **Auth Pages** | Login with an API health indicator, registration and forgot password with CAPTCHA, reset password and email verification. Registration keeps a names-only draft for 30 minutes. | [`components/auth`](../src/frontend/src/lib/components/auth) |

## Infrastructure & DevOps

| Feature | What you get | Where |
|---|---|---|
| **Aspire Local Dev** | One `dotnet run` starts the API, SvelteKit, PostgreSQL, RustFS, MailPit and the Aspire Dashboard. | [Local Development (Aspire)](development.md#local-development-aspire) |
| **Production Docker** | Multi-stage Dockerfiles for API and frontend, non-root users; the API image includes a HealthProbe binary. | [API Dockerfile](../src/backend/MyProject.WebApi/Dockerfile), [frontend Dockerfile](../src/frontend/Dockerfile) |
| **Project Initialization** | A one-time init script (macOS, Linux, Windows) renamed the solution, set the ports, generated the dev secrets and seed credentials, and created the initial migration, then removed itself. | Removed after init |
| **CI Pipeline** | GitHub Actions with path filters, so backend-only PRs skip frontend checks and vice versa. High and critical dependency advisories [block the merge](troubleshooting.md#dependency-audit-fails). ReportGenerator coverage. | [`ci.yml`](../.github/workflows/ci.yml) |
| **Code Scanning** | CodeQL scans C# and JavaScript/TypeScript (not `.svelte` files) on pull requests, pushes to `master` and weekly. Private repositories [opt in](troubleshooting.md#codeql-is-skipped-or-cannot-upload). | [`codeql.yml`](../.github/workflows/codeql.yml) |
| **Docker Validation** | CI builds the API or frontend image, with layer caching, when its Dockerfile or dependencies change. | [`docker.yml`](../.github/workflows/docker.yml) |
| **Dependabot** | Weekly NuGet, npm and GitHub Actions updates; NuGet and npm minor and patch updates are grouped. | [`dependabot.yml`](../.github/dependabot.yml) |
| **Environment Config** | `appsettings.json` defines every option, `appsettings.Development.json` holds dev values, env vars override both. | [Configuration](development.md#configuration) |
| **Production Hardening** | Dev config stripped from images, reverse proxy trust, and a startup failure on `AllowAllOrigins=true` outside Development. | [Must Do](before-you-ship.md#must-do) |
| **Claude Code** | 19 skills, path-scoped convention rules, 7 agents (an engineer, five reviewers, a tech writer), a `ship-pr` workflow and lifecycle hooks. | [`.claude/README.md`](../.claude/README.md) |

Back to the [README](../README.md) / [docs index](../README.md#documentation).
