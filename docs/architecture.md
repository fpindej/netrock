# Architecture

> **Covers:** how the pieces fit: components, layers, where code goes, the request path, where authority lives, tests and folders. **Read this if:** you are about to change code and want the mental model first.

**TL;DR**
- An API-first .NET 10 monolith, with a SvelteKit frontend that proxies `/api/*` to it (BFF).
- Clean Architecture layers. Architecture tests check the dependency direction, and a violation fails `dotnet test`.
- Every error response is ProblemDetails (RFC 9457).
- Authority is decided by one resolver and one evaluator: `IRoleAuthorityResolver` resolves roles and `PermissionEvaluator` decides permission checks.
- 4 backend test projects, and `dotnet test` runs without Docker or PostgreSQL.

---

## Components

| Component | What it does | Local (Aspire) | Production |
|---|---|---|---|
| SvelteKit frontend | Serves the UI and proxies `/api/*` to the API (BFF) | Base port (13000 by default); 5173 with bare `pnpm dev` | Container on port 3000 |
| .NET API | The public API: controllers, auth, business logic | Base port + 2 (13002 by default) | One container on port 8080 ([why one](before-you-ship.md#running-more-than-one-api-instance)) |
| PostgreSQL | EF Core data, audit trail, Hangfire job storage, Data Protection keys | Aspire container | Your database |
| S3 storage | Blob storage for files such as avatars | RustFS container | S3-compatible storage |
| Hangfire | Recurring and fire-and-forget background jobs | Inside the API process | Inside the API container |
| SMTP (MailKit) | Transactional email from Fluid templates, queued through Hangfire with retries when job scheduling is on (default) | MailPit | Your SMTP server |
| OpenTelemetry | Traces, logs and metrics | Aspire Dashboard | Your OTLP endpoint |

The system overview diagram is in the [README](../README.md), the OAuth providers in [Features](features.md#backend), and the full port map in [Development](development.md#services-and-ports).

---

## Layers

Backend project references. Arrows point from the project that references to the project it depends on; AppHost only starts WebApi.

```mermaid
flowchart TB
    AppHost["AppHost (Aspire)"]
    WebApi
    ServiceDefaults
    Infrastructure
    Application
    Domain
    Shared

    AppHost -. "starts (AddDotnetProject, no reference)" .-> WebApi
    WebApi -- references --> Infrastructure
    WebApi -- references --> ServiceDefaults
    Infrastructure -- references --> Application
    Infrastructure -- references --> Domain
    Application -- references --> Domain
    Application -- references --> Shared
```

- Architecture tests enforce this direction: Shared depends on no other project, Domain not on Application, Infrastructure or WebApi, Application not on Infrastructure or WebApi, and Infrastructure never on WebApi. A violation fails `dotnet test`, not `dotnet build`.
- A typical feature touches Domain, Application, Infrastructure and WebApi. See [Where Code Goes](#where-code-goes).

---

## Where Code Goes

| Kind of code | Layer | Path |
|---|---|---|
| Entities (`BaseEntity` adds audit and soft-delete fields to entities you add) | Domain | `src/backend/MyProject.Domain/` |
| Service interfaces, DTOs, permissions | Application | `src/backend/MyProject.Application/` |
| Service implementations (`internal`), EF Core, Identity, caching, jobs, storage, email, OAuth | Infrastructure | `src/backend/MyProject.Infrastructure/` |
| Result pattern, error types, cross-cutting utilities | Shared | `src/backend/MyProject.Shared/` |
| Controllers, middleware, validation, authorization | WebApi | `src/backend/MyProject.WebApi/` |
| Components, one folder per feature with a barrel `index.ts` | Frontend | `src/frontend/src/lib/components/{feature}/` |
| Authenticated pages (sidebar layout) | Frontend | `src/frontend/src/routes/(app)/` |
| Public pages (login, register, password reset, email verification, OAuth callback) | Frontend | `src/frontend/src/routes/(public)/` |
| Translations | Frontend | `src/frontend/src/messages/{locale}/` |

For the steps, see [Adding a Feature](development.md#adding-a-feature).

---

## Request Lifecycle

One request from the browser to a response. Every rejection, from the proxy or the API, comes back as ProblemDetails.

```mermaid
sequenceDiagram
    participant B as Browser
    participant P as SvelteKit proxy
    participant API as API pipeline
    participant C as Controller
    participant S as Service
    B->>P: /api/* request with cookies
    alt Foreign Origin on POST, PUT, PATCH, DELETE
        P-->>B: 403 ProblemDetails
    end
    P->>API: Allowlisted headers and cookies
    alt Rate limit exceeded
        API-->>P: 429 ProblemDetails
    else Not signed in or missing permission
        API-->>P: 401 or 403 ProblemDetails
    end
    API->>C: Routed request
    C->>S: Call Application interface
    Note over S: internal Infrastructure<br/>class, may use<br/>MyProjectDbContext
    S-->>C: Result or Result<T>
    alt Success
        C-->>P: 2xx with response DTO
    else Failure
        C-->>P: ProblemDetails via<br/>ProblemFactory.Create
    end
    P-->>B: Response, server headers stripped
```

- The browser only talks to the SvelteKit server. The proxy is the catch-all route in `src/frontend/src/routes/api/[...path]/`.
- In order: the proxy rejects a foreign `Origin` on POST, PUT, PATCH and DELETE (403); the API rate limits (429) and checks authentication and permissions (401 or 403); the controller turns a failed `Result` into ProblemDetails with `ProblemFactory.Create`; the proxy strips server headers from the response.
- How each protection behaves is in [Security](security.md): [Authorization](security.md#authorization), [Rate Limits](security.md#rate-limits), and [Transport, CORS and CSRF](security.md#transport-cors-and-csrf).

---

## Authority and Tenancy

Accounts and platform administration are global. Workspace operations require an explicit destination in both deployment modes.

| Type | Layer | Role |
|---|---|---|
| `WorkspaceAuthorityReader` | Infrastructure | Resolves one active membership. Approved owners receive the local catalog and other members receive only their assigned grants. Delegation checks each eligible role separately. Admission and protected operations use this authority. |
| `IRoleAuthorityResolver` | Infrastructure | Resolves platform assignments by ID for `/users/me`, global hierarchy checks and role management. |
| `PermissionEvaluator` | Application | Decides every permission check. |
| `PermissionEscalationGuard`, `IPlatformOperatorGuard` | Infrastructure | Enforce the invariants. |
| `RoleManageAuthority`, `UserAssignmentAuthority`, `RolePlacementCalculator` | Infrastructure | Pure rules for role management, user role assignment and role placement. Mutations enforce them; read models report them. |
| `ITenantContext` | Application | Starts unresolved. Only admitted workspace routes enter `Tenant`. The recurring job dispatcher enters `System`. See [request scopes](multitenancy.md#request-scopes). |

The user role editor submits the role ID from the assignment read model. Both the ID routes and legacy name routes share the same checks and persist the assignment by user and role ID. See [role assignment](security.md#user-role-assignment-read-model).

The platform role editor manages platform roles. Workspace roles and their assignments belong to a single workspace. Legacy tenant role rows are migration inputs. See [authority checks](security.md#multitenancy-seam) and the [upgrade procedure](workspace-cutover.md).

---

## Testing

| Project | Covers |
|---|---|
| `MyProject.Unit.Tests` | Result pattern, error messages, phone normalization, base entity, roles, permissions |
| `MyProject.Component.Tests` | Services with mocked dependencies: auth (login, register, refresh, token rotation, 2FA), admin (hierarchy, role assignment, lock and delete), role management, user service, OAuth external auth |
| `MyProject.Api.Tests` | The full HTTP pipeline: status codes, auth gates, ProblemDetails shape, validators, response contracts, permission enforcement, 2FA and OAuth endpoints |
| `MyProject.Architecture.Tests` | Layer direction, naming, access modifiers, the authority seams (raw role-claim readers, who may enter the system tenant scope, log enrichment reading only the user id), and the console-only bootstrap logger used only by `Program` |

Run them all from the repository root:

```bash
dotnet test src/backend/MyProject.slnx -c Release
```

The tests run in-process, so you need no Docker or PostgreSQL. The Component and API tests use the EF Core InMemory provider.

---

## Project Structure

<details>
<summary>Folder tree</summary>

```
src/
|-- backend/
|   |-- MyProject.AppHost/        # Aspire orchestration for local development
|   |-- MyProject.ServiceDefaults/ # Shared service defaults (OpenTelemetry)
|   |-- MyProject.{Shared,Domain,Application,Infrastructure,WebApi}/  # See Where Code Goes
|   |-- HealthProbe/              # Health probe binary shipped in the API image
|   +-- tests/                    # Unit, Component, Api, Architecture (see Testing)
|
+-- frontend/src/
    |-- lib/
    |   |-- api/                  # Type-safe API client + generated OpenAPI types
    |   |-- auth/                 # Auth helpers and middleware
    |   |-- components/
    |   |   |-- admin/            # Tables, cards, editors, OAuth management
    |   |   |-- auth/             # Login, register, CAPTCHA, 2FA, password reset
    |   |   |-- common/           # PageHeader, EmptyState, FieldError
    |   |   |-- dashboard/        # Account status, quick actions, guides
    |   |   |-- layout/           # Sidebar, header, command palette, theme, language
    |   |   |-- oauth/            # Provider buttons, connected accounts, icons
    |   |   |-- profile/          # Profile editing, avatar management
    |   |   |-- settings/         # Password change, 2FA setup, account deletion
    |   |   +-- ui/               # shadcn-svelte
    |   |-- config/               # i18n, routes, server
    |   |-- hooks/, schemas/, types/
    |   |-- state/                # Reactive state (.svelte.ts): theme, shortcuts, health, breadcrumb
    |   +-- utils/                # Permissions, platform detection, audit labels, class merging
    |-- routes/
    |   |-- (app)/                # admin, dashboard, profile, settings
    |   |-- (public)/
    |   +-- api/                  # API proxy (origin-checked)
    +-- messages/                 # en, cs
```

</details>

---

Back to the [README](../README.md) / [docs index](../README.md#documentation).
