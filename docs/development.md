# Development

> Back to [README](../README.md)

## Local Development (Aspire)

Aspire is the sole local development workflow. It starts all infrastructure (PostgreSQL, RustFS, MailPit) as containers and launches the API and frontend dev server.

```bash
dotnet run --project src/backend/MyProject.AppHost
```

The Aspire Dashboard URL appears in the console. All service URLs (API docs, pgAdmin, RustFS, MailPit) are linked from the Dashboard.

> **Note:** The AppHost pins the Aspire CLI to its own package version (`AspireCliInvocationMode=DnxPinned`), so a global `aspire` on your PATH is never used. The first build of the AppHost on a machine downloads that CLI bundle (orchestrator and dashboard, a few hundred MB) into `~/.aspire` through `dnx` from the .NET 10 SDK. No manual install is needed, but that first build requires network access to nuget.org. If it fails, see [Troubleshooting](troubleshooting.md#first-apphost-build-is-slow-or-fails-with-aspire009).

> **Note:** The init scripts launch Aspire with `DOTNET_DASHBOARD_UNSECURED_ALLOW_ANONYMOUS=true` so the dashboard opens without a login token. When running `dotnet run` manually, you'll need the token from the console output (or set the same variable).

### Debugging with breakpoints in Rider/VS

Launch the AppHost project from your IDE. The API runs as a separate process that the AppHost builds and starts itself (`AddDotnetProject`), so debugging it depends on your IDE's Aspire launcher support. There is no file watcher: after changing API code, use the `api` resource's Rebuild command in the Aspire Dashboard to rebuild and restart it. Infrastructure containers are still managed by Aspire.

### Configuration

Behavioral config (log levels, rate limits, JWT lifetimes, CORS, seed users, OAuth providers) lives in `appsettings.Development.json`. Infrastructure connection strings are injected by Aspire via environment variables - no manual config needed.

### Email Testing

MailPit captures all outgoing emails locally. Access the MailPit web UI from the Aspire Dashboard (port `BASE_PORT + 8`). Email verification, password reset, invitation, and 2FA disable notification emails all appear there immediately.

---

## Claude Code Skills

NETrock ships with 19 native Claude Code skills that automate common development tasks (plus the template-only `/init-verify`). Type `/` in Claude Code to see all available skills.

Key skills for daily development:

| Skill | When to use |
|---|---|
| `/new-endpoint` | Adding an API endpoint to an existing feature |
| `/new-entity` | Creating a new backend entity with EF Core config |
| `/new-page` | Creating a new frontend page with routing and i18n |
| `/gen-types` | After changing backend DTOs or endpoints |
| `/create-pr` | When your work is ready for review |
| `/review-pr` | Reviewing someone else's PR |
| `/verify` | Before committing - runs the checks for the stacks that changed |
| `/polish-ui` | Building or polishing a UI surface, with real-browser verification |

The project context files (`CLAUDE.md`, `FILEMAP.md`) plus path-scoped rules (`.claude/rules/`), agents, and lifecycle hooks provide Claude Code with deep understanding of the architecture and conventions. For a full feature, chain `/new-entity`, `/new-endpoint`, `/gen-types`, and `/new-page`. No separate onboarding needed.

---

## Database Migrations

```bash
dotnet ef migrations add <Name> \
  --project src/backend/<YourProject>.Infrastructure \
  --startup-project src/backend/<YourProject>.WebApi \
  --output-dir Persistence/Migrations
```

Migrations auto-apply on startup in Development.

---

## Production Deployment

Production deployment is up to you. The project provides production-ready Dockerfiles (`src/backend/MyProject.WebApi/Dockerfile` and `src/frontend/Dockerfile`) but does not prescribe an orchestrator, build pipeline, or registry. Use whatever fits your infrastructure.

See [Before You Ship](before-you-ship.md) for the configuration checklist.
