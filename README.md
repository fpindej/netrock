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
- Single tenant today. Multitenancy is planned ([#590](https://github.com/fpindej/netrock/issues/590)) and the authority seam is already in place ([details](docs/multitenancy.md)).

**Good fit:** you are starting an API-first .NET product on PostgreSQL and want to skip building the common foundation yourself.\
**Not a fit:** you need a database other than PostgreSQL, microservices, a frontend other than SvelteKit without replacing it yourself, or multiple tenants now.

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
| Admin and roles | Users, roles with levels, jobs, OAuth providers, audit trail | [Backend](docs/features.md#backend) |
| Backend platform | Result pattern, ProblemDetails, Hangfire jobs, email templates, S3 storage, OpenAPI | [Backend](docs/features.md#backend) |
| Frontend | Svelte 5, typed API client, shadcn-svelte, command palette, i18n, dark mode | [Frontend](docs/features.md#frontend) |
| Local dev and CI | One-command Aspire stack, Dockerfiles, init script, GitHub Actions | [Infrastructure](docs/features.md#infrastructure--devops) |

## Quick Start

Already initialized? Run `dotnet run --project src/backend/MyProject.AppHost`, then see [Development](docs/development.md).

> **Use the [NETrock Generator](https://netrock.dev) to pick your features and get a ready-to-run project.** No cloning: choose what you need, download, and start building. Want everything, or plan to contribute? Clone the full template below.

**Prerequisites:** [Docker](https://www.docker.com/), [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0), [Node.js 24+](https://nodejs.org/) with `corepack enable` for pnpm, [Git](https://git-scm.com/).

```bash
git clone https://github.com/fpindej/netrock.git my-saas
cd my-saas
./init.sh                     # Windows: .\init.ps1
dotnet run --project src/backend/MyProject.AppHost
```

Init can launch Aspire for you at the end; run the last line to start it yourself or again later. Aspire starts PostgreSQL (with pgAdmin), RustFS and MailPit as containers, then the API and the SvelteKit dev server. Open the frontend at `http://localhost:13000` (default base port).

Sign in as the Superuser, the platform operator with full access, using the credentials you gave init (defaults: `superuser@test.com` / `Superuser123!`). They are stored in `appsettings.Development.json`.

<details>
<summary><b>Init options and ports</b></summary>

Init asks for a project name, a base port (default 13000) and the Superuser email and password, then renames everything. A checklist lets you create the initial migration, build and run tests, commit to git, and launch Aspire.

- **Non-interactive:** both scripts take the same options (`--help` / `-Help` lists them), for example `./init.sh --name MyApi --port 14000 --yes` or `.\init.ps1 -Name MyApi -Port 14000 -Yes`.
- **Windows:** runs on Windows PowerShell 5.1 or PowerShell 7 (CI tests PowerShell 7). If the execution policy blocks it, see [troubleshooting](docs/troubleshooting.md#powershell-execution-policy-blocks-initps1-windows).
- **ZIP download:** `init.sh` is committed as executable; if you get "permission denied" (for example after a ZIP download), run `chmod +x init.sh` ([troubleshooting](docs/troubleshooting.md#permission-denied-running-initsh), template only).

| Service | URL |
|---|---|
| Aspire Dashboard | Shown in the console; links API docs, pgAdmin and RustFS |
| Frontend | `http://localhost:<BASE_PORT>` (default `http://localhost:13000`) |
| MailPit (email testing) | `http://localhost:<BASE_PORT + 8>` |
| Everything else | [Services and ports](docs/development.md#services-and-ports) |

</details>

Next: [Development](docs/development.md) for the daily loop (`/new-feature` with Claude Code). Deploying? Start with [Before You Ship](docs/before-you-ship.md).

## Claude Code Integration

NETrock ships 20+ [Claude Code](https://docs.anthropic.com/en/docs/claude-code) skills. Type `/` in Claude Code to list them; Claude Code also loads the relevant skill on its own when it plans work.

| Skill | What it does |
|---|---|
| `/new-feature` | Scaffold a full-stack feature from entity to frontend page |
| `/new-endpoint` | Add an API endpoint to an existing feature controller |
| `/gen-types` | Regenerate frontend API types from the backend OpenAPI spec |
| `/create-pr` | Create a PR with session docs, reviews and labels |
| `/review-pr` | Review a PR for production-readiness |

More skills: `/new-entity` (entity with EF Core configuration and migration), `/new-page` (page with routing, i18n and navigation), `/review-design` (UI/UX standards review), `/polish-ui` (taste brief, guidelines audit, real-browser verification), `/create-issue` and `/create-release` (GitHub issue with labels, release with generated notes).

Also included: `CLAUDE.md` and `FILEMAP.md` as context files, 13 specialized agents (`.claude/agents/`), lifecycle hooks for auto-formatting, safety gates and quality checks (`.claude/hooks/`), plugins enabled in `.claude/settings.json` (C# and TypeScript LSP plus the official .NET, Aspire and Svelte skill packs), and a Playwright MCP server (`.mcp.json`) for browser checks. See [`.claude/README.md`](.claude/README.md) for how it fits together.

## Documentation

| Group | Pages |
|---|---|
| Getting started | [Quick Start](#quick-start) · [Development](docs/development.md) · [Troubleshooting](docs/troubleshooting.md) |
| Building | [Adding a Feature](docs/development.md#adding-a-feature) · [Architecture](docs/architecture.md) · [Features](docs/features.md) · [Security](docs/security.md) · [Multitenancy](docs/multitenancy.md) |
| Shipping | [Before You Ship](docs/before-you-ship.md) |
| Reference | [`CLAUDE.md`](CLAUDE.md) · [`FILEMAP.md`](FILEMAP.md) · [`.claude/README.md`](.claude/README.md) · [Backend conventions](.claude/skills/backend-conventions/SKILL.md) · [Frontend conventions](.claude/skills/frontend-conventions/SKILL.md) · [Contributing](CONTRIBUTING.md) · [Security policy](SECURITY.md) |

## Contributing and Support

Contributions are welcome: see [CONTRIBUTING.md](CONTRIBUTING.md). NETrock is free and open source under the [MIT License](LICENSE). If it saves you time, consider supporting its development:

<a href="https://buymeacoffee.com/fpindej" target="_blank"><img src="https://cdn.buymeacoffee.com/buttons/v2/default-yellow.png" alt="Buy Me A Coffee" height="50"></a>

Star the repo on [GitHub](https://github.com/fpindej/netrock) · Join the [Discord](https://discord.gg/5rHquRptSh) · Need custom development, consulting, or training? [Get in touch](mailto:contact@mail.pindej.cz)
