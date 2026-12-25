# Contributing to MyProject

> Security issues: report them privately as described in [SECURITY.md](SECURITY.md).

## Getting Started

1. Install the prerequisites listed in the [README](README.md#prerequisites).
2. Start the stack: `dotnet run --project src/backend/MyProject.AppHost`
3. Read [CLAUDE.md](CLAUDE.md) for the conventions and [FILEMAP.md](FILEMAP.md) for change impact.

## Making Changes

- Branch from the default branch; never push to it directly.
- Use Conventional Commits: `type(scope): imperative description`.
- Add tests with every feature.
- After a backend API change, regenerate the frontend types: `cd src/frontend && pnpm run api:generate`.

## Checks

Run these before opening a pull request and fix every failure:

```bash
# Backend (src/backend/ changed)
dotnet build src/backend/MyProject.slnx -c Release && dotnet format src/backend/MyProject.slnx --verify-no-changes --no-restore && dotnet test src/backend/MyProject.slnx -c Release --no-build

# Frontend (src/frontend/, AuditActions.cs, AppPermissions.cs or ErrorMessages.cs changed)
cd src/frontend && pnpm run test && pnpm run format && pnpm run lint && pnpm run check
```

The frontend tests need Chromium. Install it once, and again after a Playwright update: `cd src/frontend && pnpm exec playwright install --only-shell chromium`.

If the C# format check fails, run `dotnet format src/backend/MyProject.slnx`. It cannot fix naming violations; rename those by hand. The rules are in `src/backend/.editorconfig`.

`pnpm run check` compiles the Paraglide messages itself and must report 0 errors.
