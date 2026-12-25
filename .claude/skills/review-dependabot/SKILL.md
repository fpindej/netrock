---
description: Review a Dependabot PR (NuGet, npm or GitHub Actions) in a disposable worktree and give a SAFE TO MERGE / NEEDS MANUAL REVIEW / DO NOT MERGE verdict, applying the project's LTS-only .NET policy. Use when a Dependabot PR is opened or when asked whether a dependency bump is safe.
context: fork
agent: Explore
allowed-tools: Read, Glob, Grep, Bash, WebFetch
argument-hint: "[PR number or URL]"
---

**Open Dependabot PRs:**
!`gh pr list --author 'app/dependabot' --json number,title --jq '.[] | "#\(.number) \(.title)"' 2>/dev/null | head -10 || echo "(none found)"`

## Safety first

This skill builds and tests PR code locally, which executes it (MSBuild targets, test code, package scripts).

1. `gh pr view {n} --json number,title,headRefName,body,labels,author,files`. If the author is not `app/dependabot`, stop and report. Never run this for another author.
2. Never `gh pr checkout` (it switches the user's branch). Use a disposable worktree:
   ```bash
   git fetch origin pull/{n}/head
   git worktree add /tmp/dependabot-{n} FETCH_HEAD
   # ... verify ...
   git worktree remove --force /tmp/dependabot-{n}
   ```
3. Frontend installs use `pnpm install --ignore-scripts`. If the package genuinely needs its install scripts, do not run them: the verdict is NEEDS MANUAL REVIEW.

## Scope (from `.github/dependabot.yml`)

| Ecosystem | Files | Notes |
|---|---|---|
| nuget (`/src/backend`) | `src/backend/Directory.Packages.props` | Groups: `aspire` (listed first), then `minor-and-patch`. A grouped PR carries many packages. |
| nuget (`dotnet-ef`) | `.config/dotnet-tools.json` | Keep it in step with `FrameworkVersion` in `Directory.Packages.props` (EF Core uses that version). |
| npm (`/src/frontend`) | `package.json`, `pnpm-lock.yaml` | Group `minor-and-patch`. |
| github-actions (`/`) | `.github/workflows/*.yml` | Nothing to build. Check the action's changelog, its inputs and outputs, and runner changes. |

## Project policy

- **LTS .NET only.** STS releases (.NET 11) are skipped; the next TFM move is .NET 12 (#637). Framework-aligned packages (`Microsoft.AspNetCore.*`, `Microsoft.EntityFrameworkCore.*`, `Microsoft.Extensions.*` incl. Caching.Hybrid, `Microsoft.Bcl.Cryptography`, `Npgsql.EntityFrameworkCore.PostgreSQL`, `Serilog.AspNetCore`, `dotnet-ef`) have their majors ignored in `dependabot.yml` and move only with the TFM upgrade in `Directory.Build.props`. `Directory.Packages.props` has a comment on each hold. A PR that still proposes such a major is DO NOT MERGE.
- Some `Microsoft.Extensions.*` packages (Http.Resilience, ServiceDiscovery, TimeProvider.Testing) can run on 11.x while their net10 dependency group stays on 10.0.x runtime packages. Dependabot will not propose those majors, so they move by hand (#638). Any 11.x that targets net11 only or pulls .NET 11 runtime packages (NU1605 against the framework pins) stays on 10.x.
- `Aspire.*` and `CommunityToolkit.Aspire.*` move in lockstep. A PR that splits them is NEEDS MANUAL REVIEW.
- `typescript` stays on 6 because typescript-eslint and openapi-typescript need its classic `ts.*` compiler API, which TypeScript 7 does not ship: a `typescript` 7 bump is DO NOT MERGE while typescript-eslint peers `<6.1.0`. TypeScript 7 already does the type check, side by side as `@typescript/native` (an npm alias of `typescript`) through `svelte-check --tsgo` and `@sveltejs/ts-content-mapper`. It is pinned to `7.1.1-rc` until 7.1 ships stable; moving it to `^7.1` is a manual step, since Dependabot may not propose updates for an npm alias. A bump of it or of the content mapper is SAFE TO MERGE only if `pnpm run check` still reports 0 errors, and its version must stay inside the optional `@typescript/native` peer range of `@typescript-eslint/typescript-estree` (strict peers fail the install otherwise; the lint itself stays on TypeScript 6 unless its experimental backend is turned on). `@types/node` follows the Node major of the `node:` images in `src/frontend/Dockerfile` and CI (26 today): a newer major is DO NOT MERGE until the runtime moves. The `@types/node` major and the `typescript` major and minor updates are ignored in the npm block of `dependabot.yml`; lift those entries when typescript-eslint supports TypeScript 7 or the runtime moves.
- `pnpm.peerDependencyRules.allowedVersions` in `src/frontend/package.json` carries one narrow peer exception, `openapi-typescript>typescript` (its latest release still peers TypeScript 5). When a bump makes it unnecessary (the package's own peer range now matches), drop that entry in the same PR.
- `corepack@0.37.0` is pinned in `src/frontend/Dockerfile` and `.github/workflows/init-scripts.yml` (Node 25+ no longer bundles corepack). Dependabot does not track it; bump it by hand when a pnpm or Node move needs a newer corepack. `engines.node` in `src/frontend/package.json` is `>=26` with `engine-strict`, so the npm updater must pick Node 26 from it: if frontend update jobs fail with `ERR_PNPM_UNSUPPORTED_ENGINE`, that is the cause.
- `pnpm.overrides` scopes `bits-ui>runed` and `svelte-toolbelt>runed` to `^0.38.0`, the first runed whose peer accepts Kit 3 (bits-ui 2.24 still depends on `runed ^0.35.1`). Remove both entries once bits-ui and svelte-toolbelt depend on `runed >=0.38`; a bits-ui bump that pulls a runed outside the override is NEEDS MANUAL REVIEW.

## Evaluate

- Bump type per package. For majors, and for any package with breaking notes, read the changelog linked from the PR body (`WebFetch`).
- Usage: find direct references (`grep` the namespace or import under `src/backend/` and `src/frontend/src/`, and the `.csproj` files) and decide production vs dev-only. Transitive-only packages are lower risk.
- Run the tests every time, in the worktree, as one Release compile:
  - Backend: `dotnet build /tmp/dependabot-{n}/src/backend/MyProject.slnx -c Release && dotnet test /tmp/dependabot-{n}/src/backend/MyProject.slnx -c Release --no-build`
  - Frontend: `cd /tmp/dependabot-{n}/src/frontend && pnpm install --ignore-scripts && pnpm exec playwright install --only-shell chromium && pnpm run test && pnpm run check`
- Passing tests never override known breaking changes. When in doubt, NEEDS MANUAL REVIEW.

## Output

```
## Dependabot Review: #{n} {package or group} {old} -> {new}

**Bump type**: patch / minor / major (per package for groups)
**Scope**: backend / frontend / actions
**Dependency type**: production / dev-only
**Test result**: PASS / FAIL (counts per suite) / not applicable

### Risk assessment
{changelog highlights, breaking changes, usage impact, policy hits}

### Verdict: SAFE TO MERGE / NEEDS MANUAL REVIEW / DO NOT MERGE
{reasoning}
```

| Verdict | When |
|---|---|
| SAFE TO MERGE | Patch or minor, tests pass, no breaking or deprecation notes that affect our usage, no advisories, no policy hit |
| NEEDS MANUAL REVIEW | Major with passing tests, deprecation warnings, install scripts required, widely used unfamiliar package, split Aspire group, tracked migration |
| DO NOT MERGE | Tests fail because of the update, breaking changes that hit our usage, security concerns in the new version, a framework-aligned major ahead of the TFM move |
