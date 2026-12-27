# MyProject

<!-- Describe MyProject in one or two sentences. -->

A .NET 10 API (Clean Architecture) with a SvelteKit (Svelte 5) frontend, created from the NETrock template.

## Quick Start

### Prerequisites

- Docker, running
- .NET 10 SDK (the exact version is pinned in `global.json`)
- Node.js 26 or later, with pnpm enabled through corepack: `npm install -g corepack && corepack enable` (Node 25+ no longer bundles corepack)
- Git

### Run

For multiple workspaces from day one, [enable them before the first launch](docs/enable-multiple-workspaces.md#start-a-new-database-in-multiple-workspace-mode).

```bash
dotnet run --project src/backend/MyProject.AppHost
```

Aspire starts PostgreSQL, RustFS and MailPit as containers, then the API and the frontend dev server. The dashboard sign-in link appears in the console.

| Service | URL |
|---|---|
| Frontend | http://localhost:{INIT_FRONTEND_PORT} |
| API reference (Scalar) | http://localhost:{INIT_API_PORT}/scalar |
| Aspire dashboard | https://localhost:{INIT_DASHBOARD_PORT} |

pgAdmin, RustFS and MailPit use the ports right after the API port and are linked from the dashboard. The full port table is in [docs/development.md](docs/development.md#services-and-ports).

### Development login

A superuser is seeded for local development from `src/backend/MyProject.WebApi/appsettings.Development.json` (`Seed:Users`). It exists only for local development: never reuse these credentials anywhere else. See [docs/before-you-ship.md](docs/before-you-ship.md).

### First workspace

As the platform operator, invite a separate account under **Users**. Complete password setup using MailPit. In **Platform → Workspaces**, nominate that verified account as owner. Sign in as the nominee and accept on **Home**. The owner manages members and local roles. See [where to manage access](docs/multitenancy.md#where-to-manage-access).

### Optional assistant

Open **Platform → Assistant settings** to choose a model, save a provider key and enable chat. Init prepares [local development](docs/assistant.md#local-development) for the current user. Production requires separate configuration.

## Documentation

| Document | Covers |
|---|---|
| [docs/development.md](docs/development.md) | Daily workflow, debugging, tests |
| [docs/architecture.md](docs/architecture.md) | Layers, dependencies, request flow |
| [docs/features.md](docs/features.md) | What the backend and frontend provide |
| [docs/security.md](docs/security.md) | Authentication, authorization, PII handling |
| [docs/before-you-ship.md](docs/before-you-ship.md) | Checklist before any deployment |
| [docs/troubleshooting.md](docs/troubleshooting.md) | Common problems and fixes |
| [CLAUDE.md](CLAUDE.md) | Conventions (also used by Claude Code) |
| [FILEMAP.md](FILEMAP.md) | Which files to update together |

## License

See [LICENSE](LICENSE).
