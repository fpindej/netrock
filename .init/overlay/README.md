# MyProject

<!-- Describe MyProject in one or two sentences. -->

MyProject combines a .NET 10 API with a [SvelteKit frontend](src/frontend/README.md).

## Quick Start

### Prerequisites

- Docker, running
- .NET 10 SDK (the exact version is pinned in `global.json`)
- Node.js 26 or later, with pnpm enabled through corepack: `npm install -g corepack && corepack enable` (Node 25+ no longer bundles corepack)
- Git

### Run

```bash
dotnet run --project src/backend/MyProject.AppHost
```

Aspire starts PostgreSQL, RustFS and MailPit as containers, then the API and the frontend dev server. The dashboard sign-in link appears in the console.

{INIT_IF_SINGLE}This project starts with a single workspace. To support separate memberships and invitations later, use the [offline transition](docs/enable-multiple-workspaces.md#change-an-existing-installation).
{INIT_IF_MULTIPLE}Aspire starts in multiple-workspace mode with one pending workspace. Aspire reads `DatabasePreparation:InitializeMultipleWorkspaces` from `src/backend/MyProject.AppHost/appsettings.json`, so a new shell needs no extra setup. Outside Aspire, set `DatabasePreparation__InitializeMultipleWorkspaces=true` on the first preparation of an empty database. For existing single-workspace installations, use the [offline transition](docs/enable-multiple-workspaces.md#change-an-existing-installation).

| Service | URL |
|---|---|
| Frontend | http://localhost:{INIT_FRONTEND_PORT} |
| API reference (Scalar) | http://localhost:{INIT_API_PORT}/scalar |
| Aspire dashboard | https://localhost:{INIT_DASHBOARD_PORT} |

pgAdmin, RustFS and MailPit use the ports right after the API port and are linked from the dashboard. The full port table is in [docs/development.md](docs/development.md#services-and-ports).

### Development login

A superuser is seeded for local development from `src/backend/MyProject.WebApi/appsettings.Development.json` (`Seed:Users`). It exists only for local development: never reuse these credentials anywhere else. See [docs/before-you-ship.md](docs/before-you-ship.md).

### First workspace

The first start creates one pending workspace without members. The platform operator (the development login) sets up its owner:

1. Under **Users**, invite a separate account. This account invitation sets up a sign-in, not workspace ownership.
2. Open MailPit, follow the invitation link and set the password. This verifies the email.
3. In **Platform → Workspace directory**, choose **Nominate owner** and select the verified account.
4. Sign in as that account and accept the offer on **Home**.

The owner then manages members and local roles under **Workspace**. See [where to manage access](docs/multitenancy.md#where-to-manage-access).

{INIT_IF_SINGLE}A new ordinary account joins the workspace without permissions. The owner assigns local roles under **Workspace → Members**.
{INIT_IF_MULTIPLE}A new ordinary account joins no workspace. The owner admits each verified account with a workspace invitation under **Workspace → Members**, and the recipient accepts on **Home**. An account invitation under **Users** never grants a membership.
{INIT_IF_MULTIPLE}
{INIT_IF_MULTIPLE}To add a workspace, the operator chooses **Create workspace** in **Platform → Workspace directory**, enters a name and nominates a verified account as its first owner. That account accepts on **Home**. Creating a workspace does not give the operator a membership.

### Optional assistant

Open **Platform → Assistant settings** to choose a model, save a provider key and enable chat. Init prepares [local development](docs/assistant.md#local-development) for the current user. Production requires separate configuration.

## Documentation

| Document | Covers |
|---|---|
| [docs/development.md](docs/development.md) | Daily workflow, debugging, tests |
| [docs/architecture.md](docs/architecture.md) | Layers, dependencies, request flow |
| [docs/features.md](docs/features.md) | What the backend and frontend provide |
| [Workspace design](docs/design/SPEC.md) | Layout, accessibility and browser checks |
| [Deployment gates](docs/security-assurance.md) | Evidence to collect before admitting customers |
| [docs/security.md](docs/security.md) | Authentication, authorization, PII handling |
| [docs/before-you-ship.md](docs/before-you-ship.md) | Checklist before any deployment |
| [docs/upgrades.md](docs/upgrades.md) | Adopting later NETrock fixes without losing customizations |
| [docs/troubleshooting.md](docs/troubleshooting.md) | Common problems and fixes |
| [CLAUDE.md](CLAUDE.md) | Conventions (also used by Claude Code) |
| [FILEMAP.md](FILEMAP.md) | Which files to update together |

## License

See [LICENSE](LICENSE).
