# Architecture

> Back to [README](../README.md)

```
Frontend (SvelteKit :5173)
    |
    |  /api/* proxy (catch-all server route)
    |  Forwards cookies + headers, validates CSRF origin
    v
Backend API (.NET :8080)
    |
    |  Clean Architecture
    |  WebApi -> Application <- Infrastructure -> Domain (+Shared)
    |
    |-- PostgreSQL           - EF Core, soft delete, audit trails, Hangfire storage
    |-- RustFS               - S3-compatible blob storage (avatars, file uploads)
    |-- Hangfire             - Recurring + fire-and-forget background jobs
    |-- OAuth Providers      - Google, GitHub, Discord, Apple, Microsoft, Facebook, LinkedIn, GitLab, Slack, Twitch
    |-- SMTP (MailKit)       - Transactional email with Fluid templates, queued via Hangfire with retries
    +-- OpenTelemetry -------> Aspire Dashboard (local) / OTLP endpoint (production)
```

The backend follows Clean Architecture with **architecture tests** that enforce dependency direction at build time - Domain and Shared have zero dependencies, Application only references Domain and Shared, Infrastructure never references WebApi. Breaking these rules fails the build.

---

## Authority and Tenancy

NETrock runs as a single tenant, with seams for a tenancy layer:

- **Role scope** - every role is `Tenant` or `Platform` scope. The seeded `Superuser` is the platform operator: the only platform role, it grants every permission and operates the deployment (background jobs, OAuth providers). `Admin`, `User` and every custom role are tenant roles
- **One authority resolver** - `IRoleAuthorityResolver` (Infrastructure) turns a user's role assignments into roles, rank and permissions. Tokens, `/users/me`, the hierarchy checks and role management read it, `PermissionEvaluator` (Application) decides every permission check, and the guards (`PermissionEscalationGuard`, `IPlatformOperatorGuard`) and the pure rules (`RoleManageAuthority`, `UserAssignmentAuthority`, `RolePlacementCalculator`) enforce the invariants
- **Tenant scope per unit of work** - `ITenantContext` (Application) exposes it: HTTP requests run in `SingleTenant` and recurring jobs in `System`

The rules are in [Security](security.md#multitenancy-seam); the direction, the upgrade note and the roadmap are in [Multitenancy](multitenancy.md).

---

## Testing

NETrock is thoroughly tested across 4 test projects, covering every layer of the backend:

| Project | What it covers |
|---|---|
| **Unit Tests** | Result pattern, error messages, phone normalization, base entity, roles, permissions |
| **Component Tests** | Auth service (login, register, refresh, token rotation, 2FA), admin service (hierarchy, role assignment, lock/delete), role management, user service, OAuth external auth |
| **API Tests** | Full HTTP pipeline (status codes, auth gates, ProblemDetails shape), all validators, response contract testing, permission enforcement, rate limiting, 2FA endpoints, OAuth endpoints |
| **Architecture Tests** | Layer dependency direction, naming conventions, access modifiers, authority seams (raw role-claim readers, who may enter the system tenant scope, log enrichment reading only the user id), the console-only bootstrap logger used only by `Program` |

All tests run in-process - no Docker or PostgreSQL required:

```bash
dotnet test src/backend/MyProject.slnx -c Release
```

---

## Project Structure

```
src/
|-- backend/                          # .NET 10 API (Clean Architecture)
|   |-- YourProject.Shared/           # Result pattern, error types, cross-cutting utilities
|   |-- YourProject.Domain/           # Entities with audit fields and soft delete
|   |-- YourProject.Application/      # Interfaces, DTOs, service contracts, permissions
|   |-- YourProject.Infrastructure/   # EF Core, Identity, HybridCache, Hangfire, S3, email, OAuth
|   |-- YourProject.WebApi/           # Controllers, middleware, validation, authorization
|   +-- tests/
|       |-- YourProject.Unit.Tests/        # Pure logic tests (Result, entities, roles, permissions)
|       |-- YourProject.Component.Tests/   # Service tests with mocked dependencies
|       |-- YourProject.Api.Tests/         # HTTP integration tests + validator tests
|       +-- YourProject.Architecture.Tests/ # Dependency direction + naming enforcement
|
+-- frontend/                         # SvelteKit frontend
    +-- src/
        |-- lib/
        |   |-- api/                  # Type-safe API client + generated OpenAPI types
        |   |-- components/           # Feature-organized with barrel exports
        |   |   |-- admin/            # Admin components (tables, cards, editors, OAuth management)
        |   |   |-- auth/             # Login, register, CAPTCHA, 2FA, password reset
        |   |   |-- common/           # Shared components (PageHeader, EmptyState, FieldError)
        |   |   |-- layout/           # Sidebar, header, breadcrumbs, command palette, theme, language
        |   |   |-- oauth/            # OAuth provider buttons, connected accounts, provider icons
        |   |   |-- profile/          # Profile editing, avatar management
        |   |   |-- settings/         # Password change, 2FA setup, account deletion
        |   |   +-- ui/               # shadcn-svelte (button, card, dialog, table, command, sidebar, ...)
        |   |-- state/                # Reactive state (.svelte.ts) - theme, shortcuts, health, breadcrumb
        |   +-- utils/                # Permissions, platform detection, audit labels, class merging
        |-- routes/
        |   |-- (app)/                # Authenticated pages with sidebar layout
        |   |   |-- admin/            # User, role, job, and OAuth provider management
        |   |   |-- profile/          # User profile
        |   |   +-- settings/         # Account settings, 2FA, connected accounts
        |   |-- (public)/             # Login, register, forgot/reset password, email verification, OAuth callback
        |   +-- api/                  # CSRF-protected API proxy to backend
        +-- messages/                 # i18n translations (en, cs)
```
