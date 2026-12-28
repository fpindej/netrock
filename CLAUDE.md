# CLAUDE.md

.NET 10 API (Clean Architecture) + SvelteKit frontend (Svelte 5), run locally with Aspire.

The backend API is the core. It is public-facing and serves any client (web, mobile, other backends); the SvelteKit app is a full reference client, not a throwaway. Treat every API change as if unknown consumers depend on it.

```
Frontend (SvelteKit, base port, default 13000) -> /api/* proxy -> API (.NET, base+2) -> PostgreSQL / S3 (RustFS locally)
Backend layers: WebApi -> Application <- Infrastructure -> Domain + Shared
```

## Hard Rules

### Backend

- `Result`/`Result<T>` for all fallible operations - never throw for business logic
- `TimeProvider` (injected) - never `DateTime.UtcNow` or `DateTimeOffset.UtcNow`
- C# 14 `extension(T)` blocks for new extension methods
- Never `null!` - fix the design instead
- `ProblemDetails` (RFC 9457) for all error responses - never anonymous objects or raw strings
- `internal` on all Infrastructure service implementations
- `/// <summary>` XML docs on all public and internal API surface
- `System.Text.Json` only - never `Newtonsoft.Json`. Its pin in `Directory.Packages.props` (referenced by Infrastructure) only patches Hangfire's transitive CVE-2024-21907; keep it
- NuGet versions in `src/backend/Directory.Packages.props` only - never in `.csproj`
- `api/auth/*` and `api/users` are deliberately unversioned (not under `/api/v1`); never propose versioning them
- LTS .NET only: no STS target frameworks; framework-aligned package majors wait for the next LTS TFM move
- For schema changes, follow the migration rules in `.claude/rules/backend.md`. Describe the change in the PR and release notes.

### Frontend

- Never hand-edit `v1.d.ts` - regenerate it
- Svelte 5 Runes only - never `export let`
- `interface Props` + `$props()` - never `$props<{...}>()`
- Logical CSS only: `ms-*`/`me-*`/`ps-*`/`pe-*` - never `ml-*`/`mr-*`/`pl-*`/`pr-*`
- No `any` - define proper interfaces
- Feature folders in `#lib/components/{feature}/` with barrel `index.ts`
- shadcn-svelte components (`pnpm dlx shadcn-svelte@latest add <name>`) - never build what shadcn already provides
- Pixel-perfect responsiveness: mobile, tablet, desktop, ultrawide, landscape and portrait
- Touch targets minimum 44px on all interactive elements
- Reuse existing components and the [design system](docs/design/SPEC.md) so screens feel consistent. Follow its [motion patterns](docs/design/SPEC.md#motion) for interactions.
- No overflow: dialogs, modals and pages never show scrollbars; fit content to the viewport

### Cross-Cutting

- Security first: when convenience and security conflict, choose security. Deny by default, open selectively. Full PII compliance (`platform.users.view_pii` permission, server-side masking, no PII in logs, URLs or errors)
- Work on a feature branch; never commit to the default branch (master here)
- Atomic commits: `type(scope): imperative description` (Conventional Commits). No `Co-Authored-By` lines (`.claude/settings.json` attribution also suppresses them)
- No dead code: remove unused imports, variables, functions, files and stale references in the same commit
- No em dashes anywhere (code, comments, docs, UI). Use `-` or rewrite the sentence

## Working model

- Delegate to subagents for parallel work or independent review; do small, contained edits directly. Implementer: `engineer`.
- After non-trivial changes, run reviewers in parallel: backend -> `backend-reviewer` + `security-reviewer`; frontend -> `frontend-reviewer` + `ux-designer`; infra -> `devops-reviewer` + `security-reviewer`. Auth, permissions, PII or tokens always add `security-reviewer`.
- Subagents never commit. The main session commits each logical unit as soon as it is green, without asking.
- Features ship with tests (component, API integration, validator as applicable).
- Backend API change (endpoint, DTO, response shape): regenerate `src/frontend/src/lib/api/v1.d.ts` with `/gen-types` (`.claude/skills/gen-types/SKILL.md`).
- Before editing a file or symbol listed in `FILEMAP.md`, follow its row and update the consumers in the same commit.
- Working in a worktree from a session rooted elsewhere: read that worktree's `CLAUDE.md` and `.claude/rules/*.md` for the stacks you touch; they do not auto-load.
- Ship a PR or a stack end to end with the `ship-pr` workflow (`.claude/workflows/ship-pr.js`); PR, stack and session-doc conventions are in `/create-pr` (`.claude/skills/create-pr/SKILL.md`).

## Breaking Changes

| Layer | Breaking change |
|---|---|
| Domain entity | Renaming/removing a property, changing a type |
| Application interface/DTO | Changing a method signature, renaming/removing a field, changing nullability |
| WebApi endpoint | Changing route, method, request/response shape, status codes, error `code` values |
| Frontend API types | Always regenerated - broken by any backend DTO change |
| i18n keys | Renaming a key (all usages break) |

Before modifying: check `FILEMAP.md`, search all usages, regenerate types if the API changed, update i18n in every locale, document it in the commit body. Prefer additive changes; if breaking, update all consumers in the same PR.

## Verification

Run before every commit and fix every failure.

```bash
# Backend (src/backend/ changed)
dotnet build src/backend/MyProject.slnx -c Release && dotnet format src/backend/MyProject.slnx --verify-no-changes --no-restore && dotnet test src/backend/MyProject.slnx -c Release --no-build

# Frontend (src/frontend/, AuditActions.cs, AppPermissions.cs or ErrorMessages.cs changed)
cd src/frontend && pnpm run test && pnpm run format && pnpm run lint && pnpm run check
```

The frontend tests need Chromium. Install it once, and again after a Playwright update: `cd src/frontend && pnpm exec playwright install --only-shell chromium`.

If the format check fails, run `dotnet format src/backend/MyProject.slnx`; naming violations need a manual rename.

End-to-end smoke tests: with the AppHost running, `cd src/frontend && pnpm run test:e2e`. Run them when a change touches sign-in, two-factor authentication, role assignment, invitations or the page shell. CI runs them on every backend or frontend change. Setup and conventions: `src/frontend/README.md` (End-to-end smoke tests).

`check` compiles the Paraglide messages itself and must report 0 errors.

<!-- {INIT_TEMPLATE} -->

In the template, use `/init-verify` for runtime or visual changes. The uninitialized AppHost has placeholder configuration. Never commit EF migrations to the template.

<!-- {INIT_END} -->

In an initialized project, run `dotnet run --project src/backend/MyProject.AppHost` with Docker for runtime or visual changes.

## Pointers

- `.claude/README.md` - how the Claude Code setup fits together and why
- `.claude/rules/{backend,frontend,infra}.md` - conventions and traps, loaded when matching files are read or written
- `FILEMAP.md` - "when you change X, also update Y"
