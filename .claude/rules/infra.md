---
paths:
  - "**/Dockerfile*"
  - ".github/**"
  - "src/backend/*.AppHost/**"
  - "src/backend/Directory.*.props"
  - "init.sh"
  - "init.ps1"
  - ".config/dotnet-tools.json"
  - "global.json"
---

# Infra rules

Extends the CLAUDE.md hard rules.

- Aspire (AppHost) is local dev only. Production is platform-agnostic through the Dockerfiles; never make the API depend on running under Aspire.
- Docker build contexts: `docker build -f src/backend/MyProject.WebApi/Dockerfile src/backend` and `docker build src/frontend` (as in `.github/workflows/docker.yml`). Every `.csproj` WebApi references needs a COPY line in the restore layer. Keep the `StripDevConfig` publish switch (drops `appsettings.Development/Testing.json`), the separately published `HealthProbe` binary (no curl/wget) and the non-root `$APP_UID` final user.
- NuGet is central: `<PackageVersion>` in `src/backend/Directory.Packages.props`, versionless `<PackageReference>` in the `.csproj`. Framework-aligned packages (the major-version `ignore` list in `.github/dependabot.yml`: their next major targets the next TFM or pulls its runtime packages) move their major only with the TFM; `Microsoft.Extensions.*` packages whose net10 dependency group stays on 10.0.x may already run a newer major. `Aspire.*` and `CommunityToolkit.Aspire.*` move in lockstep (the `aspire` group is listed first in `.github/dependabot.yml` because a dependency joins the first group it matches).
- Aspire 17: `dotnet run --project src/backend/MyProject.AppHost` hands off to `aspire run`; `ASPIRE_SUPPRESS_CLI_RUN_HOOK=1` keeps it a plain process. Ports come from AppHost `Ports:Frontend`/`Ports:Api` (default 13000/13002).
- CI (`.github/workflows/ci.yml`): area jobs run from the `changes` paths filter. The `frontend` filter also matches `AuditActions.cs`, `AppPermissions.cs` and `ErrorMessages.cs` because frontend tests parse them. `api-types` runs when either area changes, regenerates `v1.d.ts` and fails when the committed file differs. `e2e` also runs when either area changes: it starts the AppHost (in the template after running `init.sh` in the checkout, because the placeholder form cannot start) with a superuser generated for the run, and uploads traces on failure, so never give that job a repository secret. High and critical advisories fail the backend `Restore` step and the frontend `pnpm audit` step. See `docs/troubleshooting.md` (Dependency audit fails). The `ci-passed` gate is the only required check: a new job goes into its `needs`, and `changes` stays there (if it fails, every area job is skipped and the gate would pass with nothing run). Procedure: `/add-ci-area` (`.claude/skills/add-ci-area/SKILL.md`).
- `init.sh` and `init.ps1` must stay behaviourally identical; change both in the same commit. `.github/workflows/init-scripts.yml` runs both.
- CodeQL (`.github/workflows/codeql.yml`) ships to generated projects and stays outside `ci-passed`. Private repositories opt in with the `CODEQL_ENABLED` variable. Keep `build-mode: none` so the job with `security-events: write` never runs the project's build, and never use `pull_request_target`. See `docs/troubleshooting.md` (CodeQL is skipped or cannot upload).
