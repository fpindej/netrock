<div align="center">

# NETrock

**A .NET 10 API and SvelteKit frontend you fork to start a real product: auth, roles, admin, jobs, email and storage already built.**

[![Generator](https://img.shields.io/badge/Generator-netrock.dev-FF6B35?logo=rocket&logoColor=white)](https://netrock.dev)
[![CI](https://github.com/fpindej/netrock/actions/workflows/ci.yml/badge.svg)](https://github.com/fpindej/netrock/actions/workflows/ci.yml)
[![.NET 10](https://img.shields.io/badge/.NET-10-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![SvelteKit](https://img.shields.io/badge/SvelteKit-Svelte_5-FF3E00?logo=svelte&logoColor=white)](https://svelte.dev/)
[![PostgreSQL](https://img.shields.io/badge/PostgreSQL-4169E1?logo=postgresql&logoColor=white)](https://www.postgresql.org/)
[![License: MIT](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE)
[![Discord](https://img.shields.io/badge/Discord-Join-5865F2?logo=discord&logoColor=white)](https://discord.gg/5rHquRptSh)
[![Ask DeepWiki](https://deepwiki.com/badge.svg)](https://deepwiki.com/fpindej/netrock)

**[Generator](https://netrock.dev)** · **[Documentation](#documentation)** · **[Quick Start](#quick-start)** · **[Discord](https://discord.gg/5rHquRptSh)**

</div>

## What Is NETrock?

- An API-first .NET 10 monolith. The API works with any client: web, mobile, other backends.
- The SvelteKit frontend is a full reference client. Keep it, or replace it and use only the API.
- Fork it, init it, own it: after init there is no dependency on the template. It is your code.
- One workspace by default. [Enable multiple workspaces](docs/enable-multiple-workspaces.md) when needed. Both modes use explicit membership checks and PostgreSQL row security.


**Good fit:** you are starting an API-first .NET product on PostgreSQL and want to skip building the common foundation yourself.\
**Not a fit:** you need a database other than PostgreSQL, microservices, or a frontend other than SvelteKit without replacing it yourself.

How the pieces connect: browsers go through the SvelteKit frontend, other clients call the API directly.

```mermaid
flowchart TB
    browser["Browser"]
    clients["Other clients<br/>(mobile, backends)"]
    frontend["SvelteKit frontend"]

    subgraph apiProcess["API process (one container)"]
        api[".NET API"]
        hangfire["Hangfire"]
    end

    storage["S3 storage"]
    db[("PostgreSQL")]
    smtp["SMTP"]

    browser -->|"pages and /api/*"| frontend
    frontend -->|"/api/* proxy, cookies"| api
    clients -->|"HTTP"| api
    api -->|"queue jobs"| hangfire
    api -->|"files (RustFS locally)"| storage
    api -->|"EF Core"| db
    hangfire -->|"job storage"| db
    hangfire -->|"email (retries)"| smtp
```

- The browser talks only to SvelteKit; its `/api/*` route proxies calls to the API and forwards the auth cookies.
- Other clients (mobile apps, other backends) call the API directly.
- Hangfire runs inside the API process and keeps its job storage in the same PostgreSQL database.
- Files go to S3-compatible storage (RustFS locally); when email is enabled (it is in local development), it is sent over SMTP; with job scheduling on (the default), it goes through a Hangfire job that retries up to 5 times.

## What You Get

| Area | Highlights | Details |
|---|---|---|
| Auth and security | Cookie sessions, TOTP 2FA, 10 OAuth providers, rate limits, PII masking | [Security](docs/security.md) |
| Workspaces | Invitations, local roles, ownership transfer, recovery and temporary operator diagnostics | [Multitenancy](docs/multitenancy.md) |
| Admin and roles | Users, roles with levels, jobs, OAuth providers, audit trail | [Backend](docs/features.md#backend) |
| Backend platform | Result pattern, ProblemDetails, Hangfire jobs, email templates, S3 storage, OpenAPI | [Backend](docs/features.md#backend) |
| Frontend | Svelte 5, typed API client, shadcn-svelte, command palette, i18n, dark mode | [Frontend](docs/features.md#frontend) |
| Local dev and CI | One-command Aspire stack, Dockerfiles, init script, GitHub Actions | [Infrastructure](docs/features.md#infrastructure--devops) |

## Quick Start

Already initialized? Run `dotnet run --project src/backend/MyProject.AppHost`, then see [Development](docs/development.md).

> **Use the [NETrock Generator](https://netrock.dev) to pick your features and get a ready-to-run project.** No cloning: choose what you need, download, and start building. Want everything, or plan to contribute? Clone the full template below.

**Prerequisites:** [Docker](https://www.docker.com/), [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), [Node.js 26+](https://nodejs.org/) with pnpm through corepack (`npm install -g corepack && corepack enable`; Node 25+ no longer bundles it), [Git](https://git-scm.com/).

```bash
git clone https://github.com/fpindej/netrock.git my-saas
cd my-saas
./init.sh                     # Windows (PowerShell 5.1 or 7): .\init.ps1
dotnet run --project src/backend/MyProject.AppHost
```

Init needs a clean working tree. It checks the prerequisites and ports, asks for a project name, base port and dev superuser credentials, and shows the plan before changing anything. It then renames `MyProject`, sets ports and secrets, builds, creates the initial migration, runs the tests and commits the result. If any step fails, it rolls the project back to exactly where it was and prints the log path.

Init can launch Aspire for you at the end; run the last line to start it yourself or again later. Aspire starts PostgreSQL (with pgAdmin), RustFS and MailPit as containers, then the API and the SvelteKit dev server. Open the frontend at `http://localhost:13000` (default base port).

Sign in as the Superuser, the platform operator, using the credentials you gave init (defaults: `superuser@test.com` / `Superuser123!`). It is seeded for local development only from `Seed:Users` in `appsettings.Development.json`; never reuse these credentials outside local development.

Open **Users** and invite a separate account. Finish the invitation using MailPit. In **Platform → Workspace directory**, nominate that verified account as the first owner. Sign in as the nominee and accept the offer on **Home**. The operator gets no automatic access to workspace content. See [first owner setup](docs/multitenancy.md#deployment-status).

Init asks whether to start with a single workspace (the default) or multiple workspaces, which support separate memberships and invitations. Unattended runs keep a single workspace unless you pass `--multitenancy` (`-Multitenancy`). Init stores the choice in the AppHost settings, so later launches need no extra setup. See [multiple workspaces](docs/enable-multiple-workspaces.md#start-a-new-database-in-multiple-workspace-mode). Upgrading a populated v2.6.3 app requires an [offline cutover](docs/workspace-cutover.md).

<details>
<summary><b>Init options and ports</b></summary>

- **Non-interactive:** both scripts take the same options (`--help` / `-Help` lists them), for example `./init.sh --name Acme --port 14000 --yes` or `.\init.ps1 -Name Acme -Port 14000 -Yes`.
- **Workspaces:** `--multitenancy` (`-Multitenancy`) starts with multiple workspaces, for example `./init.sh --name Acme --port 14000 --multitenancy --yes`.
- **Preview:** `--dry-run` (`-DryRun`) prints the plan and changes nothing.
- **Everything else:** all options, exit codes, rollback and fixes for common problems (execution policy, ZIP downloads, ports, name rules) are in [docs/initialization.md](docs/initialization.md).

| Service | URL |
|---|---|
| Aspire Dashboard | `https://localhost:<BASE_PORT + 1>` (sign-in link in the console); links API docs, pgAdmin and RustFS |
| Frontend | `http://localhost:<BASE_PORT>` (default `http://localhost:13000`) |
| MailPit (email testing) | `http://localhost:<BASE_PORT + 8>` |
| Everything else | [Services and ports](docs/development.md#services-and-ports) |

</details>

Next: [Development](docs/development.md) for the daily loop and the Claude Code skills that add a feature. Deploying? Start with [Before You Ship](docs/before-you-ship.md).

## Claude Code Integration

NETrock ships 19 [Claude Code](https://docs.anthropic.com/en/docs/claude-code) skills, plus `/init-verify`, which exists only in the un-initialized template. Type `/` in Claude Code to list them; Claude Code also loads the relevant skill on its own when it plans work.

| Skill | What it does |
|---|---|
| `/new-endpoint` | Add an API endpoint to an existing feature controller |
| `/gen-types` | Regenerate frontend API types from the backend OpenAPI spec |
| `/verify` | Run the backend and frontend checks for the stacks that changed |
| `/create-pr` | Open a PR (or one layer of a stack) with the project's body format, labels and session doc |
| `/review-pr` | Review a PR for production-readiness |

More skills: `/new-entity` (entity with EF Core configuration and migration), `/new-page` (page with routing, i18n and navigation), `/polish-ui` (taste brief, guidelines audit, real-browser verification), `/create-issue` and `/create-release` (GitHub issue with labels, release with generated notes).

Also included: `CLAUDE.md` and `FILEMAP.md` as context files, path-scoped convention rules (`.claude/rules/`), 7 agents (`.claude/agents/`: an engineer, backend/frontend/security/devops/UX reviewers, a tech writer), a `ship-pr` workflow (`.claude/workflows/`), lifecycle hooks for auto-formatting, safety gates and quality checks (`.claude/hooks/`), plugins enabled in `.claude/settings.json` (C# and TypeScript LSP plus the official .NET, Aspire and Svelte skill packs), and a Playwright MCP server (`.mcp.json`) for browser checks. See [`.claude/README.md`](.claude/README.md) for how it fits together.

## Documentation

| Group | Pages |
|---|---|
| Getting started | [Quick Start](#quick-start) · [Development](docs/development.md) · [Troubleshooting](docs/troubleshooting.md) |
| Building | [Adding a Feature](docs/development.md#adding-a-feature) · [Architecture](docs/architecture.md) · [Features](docs/features.md) · [Security](docs/security.md) · [Multitenancy](docs/multitenancy.md) |
| Shipping | [Before You Ship](docs/before-you-ship.md) · [Upgrading an Initialized App](docs/upgrades.md) |
| Reference | [`CLAUDE.md`](CLAUDE.md) · [`FILEMAP.md`](FILEMAP.md) · [`.claude/README.md`](.claude/README.md) · [Backend rules](.claude/rules/backend.md) · [Frontend rules](.claude/rules/frontend.md) · [Infra rules](.claude/rules/infra.md) · [Contributing](CONTRIBUTING.md) · [Security policy](SECURITY.md) |

## Contributing and Support

Contributions are welcome: see [CONTRIBUTING.md](CONTRIBUTING.md). NETrock is free and open source under the [MIT License](LICENSE). If it saves you time, consider supporting its development:

<a href="https://buymeacoffee.com/fpindej" target="_blank"><img src="https://cdn.buymeacoffee.com/buttons/v2/default-yellow.png" alt="Buy Me A Coffee" height="50"></a>

Star the repo on [GitHub](https://github.com/fpindej/netrock) · Join the [Discord](https://discord.gg/5rHquRptSh) · Need custom development, consulting, or training? [Get in touch](mailto:contact@mail.pindej.cz)
