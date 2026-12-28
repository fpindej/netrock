---
description: Push the current branch and open its pull request - a single PR or one layer of a stacked series - with the project's short What / Why / Heads-up / Tested body, labels, stack line and session doc. Use when asked to open, create or raise a PR, or to publish a finished branch or stack.
argument-hint: "[base branch, for a stack layer: the previous layer's branch]"
---

**Branch:** !`git branch --show-current`

!`b=$(git symbolic-ref --quiet --short refs/remotes/origin/HEAD 2>/dev/null); b=${b#origin/}; if [ -z "$b" ]; then d=$(git config --get init.defaultBranch); git rev-parse --verify --quiet "refs/heads/$d" >/dev/null && b=$d; fi; if [ -z "$b" ]; then git rev-parse --verify --quiet refs/heads/main >/dev/null && b=main || b=master; fi; echo "**Default branch:** $b"; echo; echo "**Commits ahead of $b:**"; git log --oneline "origin/$b..HEAD" 2>/dev/null || git log --oneline "$b..HEAD" 2>/dev/null; echo; { git diff --stat "origin/$b...HEAD" 2>/dev/null || git diff --stat "$b...HEAD" 2>/dev/null; } | tail -1`

For a stack layer, compare against the base branch instead of the default branch; the lines above include every lower layer.

## Before opening

- Never commit on the default branch. If you are on it, create a feature branch first.
- Commit outstanding work as Conventional Commits. Signing follows git config (`commit.gpgsign`); never pass `-S`, fresh clones may have no key. If signing is unavailable (1Password timed out, user away), commit with `git -c commit.gpgsign=false commit ...` and list every unsigned SHA in your report and under Heads-up.
- No `Co-Authored-By` lines (settings.json `attribution` also blanks them).
- Run the CLAUDE.md Verification commands for the stacks the branch touches; Tested reports their counts.
- Push: `git push -u origin <branch>`.

## Session doc

One per stack or major feature, not per PR: `docs/sessions/{YYYY-MM-DD}-{topic-slug}.md` following `docs/sessions/README.md`, committed last in the top PR as `docs: add session notes for {topic}`. A single small PR needs none. Session docs are immutable history: never rewrite old ones to match the current state.

<!-- {INIT_TEMPLATE} -->
List each new template session note and asset in `.init/cleanup.txt` so it stays out of generated apps.
<!-- {INIT_END} -->

## Body

Short and human readable. Long inventory-style bodies get rejected. Emojis sparingly (one per section lead at most).

```markdown
Closes #N            <- or "Refs #N"; for a stack layer, the stack line instead (see Stacks)

## What
One lead sentence, then 3-6 bullets on behaviour and contract changes, not files.

## Why
The problem this solves, in two or three sentences.

## Heads-up
- Anything a client or fork has to act on: response fields, new error codes, status codes, changed service signatures in fork code, i18n key renames.
- Required schema migrations and rollout order.
- Unsigned commits, with SHAs.

## Tested
- Real counts per suite, e.g. "Backend Unit 144, Architecture 18, Component 990 (+14 skipped), Api 442; frontend 450 tests; svelte-check 0 errors".
- What was checked in the browser or by hand, and where (local only, for stack layers).
```

- Title: Conventional Commit, under 70 characters.
- Breaking API changes always appear under Heads-up with the migration path. Drop Heads-up only when there is truly nothing.
- Labels, all that apply: `backend`, `frontend`, `feature`, `bug`, `security`, `documentation`.
- Screenshots only for UI-visible changes. Commit them under `docs/sessions/assets/<date>-<topic>/`, group them by breakpoint and theme, and use before/after pairs where relevant. Embed them with SHA-pinned URLs, because branch URLs 404 once the squash merge deletes the branch:
  - public repo: `https://raw.githubusercontent.com/{owner}/{repo}/{full-sha}/{path}`
  - private repo: `https://github.com/{owner}/{repo}/blob/{full-sha}/{path}?raw=1`

Open the PR with `gh pr create --base <base> --title ... --body ... --label ...`. Base is the argument if given, otherwise the default branch.

## Stacks

Multi-step work ships as a stack, so the user can test the final state before anything merges.

- Open the layers bottom-up. Layer N uses `--base <layer N-1 branch>`, and the bottom layer uses the default branch.
- The first body line is the stack line: `Stack 1/M for #issue (topic)` on the bottom layer, then `Stack N/M · based on #X (#issue topic)`.
- Each layer's What, Why and Tested cover only its own diff.
- CI runs only for pull requests into master (`.github/workflows/ci.yml`), so every layer above the bottom gets no CI. Verify each layer locally and say so in Tested.
- After amending a lower layer, run `git rebase <lower-branch>` on each upper branch (the old lower commit is skipped automatically) and push with `--force-with-lease`.
- The session doc lands in the top PR.
- `.claude/workflows/ship-pr.js` implements, reviews and verifies one layer in its worktree; this skill opens the PR for it.

## Merge

Squash-and-merge only. The user tests the whole stack from the top branch in a separate worktree, then merges bottom-up.

Report the PR URL(s), plus any unsigned SHAs.
