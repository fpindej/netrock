---
description: Convention-aware production-readiness review of a pull request - dispatches the project's reviewer agents in parallel by changed paths, runs the cross-cutting and FILEMAP checks itself, and returns one verdict. Use when asked to review or evaluate a PR or a branch before merge.
argument-hint: "[PR number or URL]"
---

Runs in the main session, not `context: fork`: a forked Explore agent could not spawn the reviewer agents (2026-08-23). Research only, never modify files. For a generic pass without project reviewers use the built-in `/code-review` (also what CI runs, `.github/workflows/claude-code-review.yml`).

**Current branch:** !`git branch --show-current`
**Open PR for this branch:** !`gh pr view --json number,title,url --jq '"#\(.number) \(.title) - \(.url)"' 2>/dev/null || echo "(no open PR)"`

## Steps

1. Resolve the PR (argument, else the current branch's): `gh pr view {n} --json number,title,body,baseRefName,headRefName,files`.
2. Write the diff to the scratchpad: `gh pr diff {n} > <scratchpad>/pr-{n}.diff`.
3. Pick the review tree. If the PR head is the checked-out branch, use the current tree. Otherwise create a disposable worktree: `git fetch origin pull/{n}/head && git worktree add <scratchpad>/pr-{n} FETCH_HEAD`. Remove it at the end with `git worktree remove --force`.
4. Dispatch the reviewers in one message, scoped by the changed paths:

   | Reviewer | When |
   |---|---|
   | `backend-reviewer` | `src/backend/**` |
   | `frontend-reviewer` | `src/frontend/**` |
   | `ux-designer` | `src/frontend/src/routes/**`, `src/frontend/src/lib/components/**` (UI-visible changes) |
   | `devops-reviewer` | `**/Dockerfile*`, `.github/**`, `src/backend/*.AppHost/**`, `src/backend/Directory.*.props`, `init.sh`, `init.ps1`, `.config/dotnet-tools.json`, `global.json` |
   | `security-reviewer` | every PR |

   Each prompt carries the PR number and intent, the diff path, the review tree path, and that reviewer's slice of the changed files. Do not restate conventions. If the review tree is not the session's root, tell the reviewer to read `<tree>/CLAUDE.md` and the matching `<tree>/.claude/rules/{backend,frontend,infra}.md` first, because path-scoped rules only auto-load for the session's own tree. Mention that `api/auth/*` and `api/users` are unversioned on purpose, so it is not reported.
5. While they run, do the checks below yourself.

## Orchestrator checks

- **Intent**: the code does what the PR body says, and the body follows `/create-pr` (Heads-up lists contract changes and migrations).
- **FILEMAP**: for each changed file that has a row in `FILEMAP.md` (Backend, Frontend and Cross-Stack Changes tables), confirm the listed consumers changed too. Use only FILEMAP entries; do not invent dependencies. Report each as `[OK]` or `[MISSING] <consumer>: <what it needs>`.
- **Cross-stack**: a DTO or endpoint change comes with a regenerated `src/frontend/src/lib/api/v1.d.ts` and updated consumers. `AuditActions.cs` / `AppPermissions.cs` changes come with their frontend counterparts.
- **i18n**: new keys exist in every locale directory.
- **Dockerfile**: a new `.csproj` referenced by WebApi has a COPY line in the WebApi Dockerfile restore layer.
- **Completeness**: new flags and props are consumed, no dead code, behaviour changes come with tests.
- **Text**: no em dashes (U+2014) anywhere in the diff.

## Verdict

Merge the reviewer reports and your checks into one report, each finding attributed to its reviewer, with file and line:

- **PASS**: what is solid, briefly.
- **FAIL**: must fix before merge. Includes security CRITICAL/HIGH, devops BLOCKER and `[MISSING]` FILEMAP consumers.
- **WARN**: suggestions, not blockers.

Final verdict: `REQUEST CHANGES` if anything is in FAIL, `APPROVE WITH SUGGESTIONS` if only WARN, otherwise `APPROVE`. Read the source around a finding before keeping it; drop style nits that linters already cover.
