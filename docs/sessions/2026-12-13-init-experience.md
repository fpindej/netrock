# Init Experience

**Date**: 2026-12-13
**Scope**: Rewrite `init.sh` and `init.ps1` against one shared spec with preflight, dry run, logged steps and automatic rollback; inject the Turnstile test key from the AppHost. Closes #625, refs #621 item 1.

## Summary

Initialization failed in ways the user could not see or recover from. Command output was hidden, so a failed build or migration left no usable trace. A failure halfway through left a half-renamed tree with intermediate commits and no way back except a fresh clone. Forks inherited the template's identity (README badges, Discord and funding links, security contact, code of conduct). The Turnstile key lived in a `src/frontend/.env.local` that init created on the init machine only, so a second clone of an initialized project could not register users (#621 item 1).

Both scripts are now rewritten from one spec that fixes phases, step titles, messages, flags and exit codes. Preflight checks everything before anything changes, every external command runs through a logged runner, and any failure or Ctrl+C before the commit rolls the tree back to the commit init started from. The AppHost injects Cloudflare's always-pass test key in run mode, so init no longer writes `.env.local`.

## Changes Made

| File | Change | Reason |
|------|--------|--------|
| `src/backend/MyProject.AppHost/Program.cs` | Set `TURNSTILE_SITE_KEY` to the always-pass test key on the frontend when `IsRunMode` | Any clone runs under Aspire without `.env.local`; publish mode is untouched |
| `FILEMAP.md` | AppHost and `.env.example` rows mention the injected key | Process environment overrides `.env*` files, so the two must stay in sync |
| `.init/overlay/`, `.init/remove.txt`, `.init/README.md` | Project-neutral README, SECURITY, CONTRIBUTING and issue templates; removal list for `.github/FUNDING.yml` and `CODE_OF_CONDUCT.md` | Template identity no longer leaks into forks; the file list is data, not code duplicated in two scripts |
| `.gitattributes` | `*.sh` and `Dockerfile*` checked out with LF | A CRLF checkout breaks `init.sh` and multi-line `RUN` instructions |
| `init.sh`, `init.ps1` | Full rewrite against the shared spec | See below |
| `.github/workflows/init-scripts.yml` | Static checks plus a smoke matrix (bash-macos, bash-linux, pwsh-linux, pwsh-windows, winps-windows) and edge-case legs (bash-linux, bash-macos, winps-windows) | Every smoke leg runs the full path (build, migration, tests); the previous matrix always skipped it |
| `docs/initialization.md` | New template-only page: steps, flags, input rules, rollback, exit codes, CI usage, init troubleshooting | One place for init behaviour; init deletes it |
| `README.md`, `CONTRIBUTING.md`, `docs/troubleshooting.md`, `docs/development.md`, `docs/before-you-ship.md`, `docs/multitenancy.md`, `.claude/skills/init-verify/SKILL.md` | Point to `docs/initialization.md`, move init entries out of troubleshooting, rewrite the `.env.local` entry, drop template URLs and the anonymous-dashboard note | Surviving docs must stay true after init removes the scripts |

What the rewritten scripts do:

- **Preflight**: environment rows (template state, git, nested repository, clean tree, git identity, signing, .NET SDK against `global.json`, Node 24, pnpm major, dotnet-ef manifest, Docker as a warning) and input rows (name rules, rename targets free, ports base to base+8 free with a suggested base). Any cross exits 3 with `Nothing was changed.`
- **Dry run**: `--dry-run` / `-DryRun` prints the plan with every rename and edited file, writes no log, exits 0.
- **Numbered steps**: `[k/N]` counts only the steps that will run; skipped steps are listed in the plan.
- **Logged command runner**: every external command's output goes to a 0600 log in the OS temp folder; on failure the script prints the last 30 lines, the exact command and the log path. Credentials and secrets are never logged.
- **Automatic rollback**: on failure or interrupt, `git reset --hard <START_SHA>`, `git clean -fd`, then `bin`/`obj` leftovers inside renamed project folders only. `--keep-on-failure` / `-KeepOnFailure` skips it and prints the manual commands.
- **Single commit** at the end (plus a baseline commit when the folder had no repository).
- **Verification step**: fails with exit 10 on any `{INIT_` placeholder or stale `MyProject` reference.

## Decisions & Reasoning

### One commit at the end

- **Choice**: no intermediate commits; one `chore: initialize <Name> from the NETrock template` commit after verification
- **Alternatives considered**: keep the previous per-phase commits
- **Reasoning**: intermediate commits made a failed run look partly done and complicated rollback. One commit gives a single rollback target and a reviewable diff. The commit is the only step without rollback; on failure init prints the two commands to finish it.

### Automatic rollback to the start SHA

- **Choice**: roll back by default; `--keep-on-failure` opts out
- **Alternatives considered**: print manual instructions only
- **Reasoning**: a clean tree at start (preflight E4) plus a repository root equal to the script folder (E3) make `reset --hard` and `clean -fd` safe and exact. Every destructive command re-checks a validated name, a full 40-hex START_SHA and the working directory inside the rollback function itself.

### Scan scope is `git ls-files`

- **Choice**: content and rename scans cover `git ls-files --cached --others --exclude-standard` (tracked plus untracked, not ignored)
- **Alternatives considered**: a filesystem walk with a prune list, as the spec first described
- **Reasoning**: a walk reached gitignored files inside the rename scope (found in review). Ignored files are the user's and are never rewritten or renamed.

### Transformation order

- **Choice**: overlays, then rename (lowercase `myproject` pass before `MyProject`), then ports, slug and secrets, then credentials last
- **Reasoning**: the lowercase pass only writes lowercase text, so the Pascal pass cannot re-match it, which removes the double-replace trap (`Myproject2`, `Amyproject`) without sentinels. Values written after the rename are never touched by it: substituting the slug first corrupted it (`MyprojectApi` gave `myprojectapi-api`), and a credential containing `MyProject` is seeded verbatim. Credentials are JSON-escaped by hand (`\` then `"`) because `ConvertTo-Json` differs between PowerShell 5.1 and 7.

### Identity files

- **Choice**: remove `CODE_OF_CONDUCT.md` (it names the template community and its enforcement contact); keep `LICENSE` unchanged
- **Reasoning**: the MIT license requires its copyright notice to stay in copies.

### Parity and overlay rules live in CONTRIBUTING, not FILEMAP

`FILEMAP.md` survives init, so rows pointing at `init.sh`, `init.ps1` or `.init/` would dangle in every fork. The "change both scripts together" and "keep `.init/overlay/` in sync" rules sit in the template's `CONTRIBUTING.md` (Development Tips), which the overlay replaces at init.

### Platform scope and allowed deviations

- **Choice**: `init.sh` supports macOS and Linux only (no Git Bash leg). `init.ps1` is Windows-first; it was tested locally on pwsh 7 only, and Windows PowerShell 5.1 and Windows itself rely on CI. `global.json` `rollForward` stays unchanged; preflight shows a warning row when `dotnet` would pick a different major.
- **Allowed deviations**: PowerShell binder errors (ambiguous prefix, missing `-Name` value) keep PowerShell's own message and code; PowerShell failure tails print stdout then stderr instead of interleaved; a non-UTF-8 file containing a token is rewritten byte-wise by bash but fails the step with exit 5 in PowerShell.
- **Unknown flags**: the echoed argument is cut at the first `=` or `:`, so a mistyped `--pasword=secret` never prints the value.

## Verification

- Review loop of devops, security and parity reviewers with adversarial verification over 8 rounds; confirmed and fixed 13, 13, 6, 3, 5, 5, 2 and 2 findings. Blockers included a path that could delete an existing `.git`, a hang in secret generation when SIGPIPE is ignored, and gitignored files inside the rename scope.
- `init.sh` on macOS under bash 3.2: interactive run via `expect`; Ctrl+C during the build with rollback and rerun; forced build failure (exit 7); forced migration failure (exit 8); missing prerequisite via `PATH` (exit 3); dirty and already-initialized trees (exit 3); non-TTY (exit 2); `NO_COLOR`/`CI` plain output; log mode 0600 without credentials.
- `init.ps1` on pwsh 7.6: help, dry run, fast and full happy paths, forced build failure with and without `-KeepOnFailure`, invalid flags, dirty and initialized trees.
- Final full runs of both scripts with hostile credentials produced identical output apart from SHAs and timings.
- The initialized project started under Aspire on base port 14300, the superuser logged in, and a new user registered without `.env.local` (Turnstile token issued, verification email in MailPit).

## Follow-Up Items

- [ ] Derive the Aspire dashboard ports in `launchSettings.json` from the base port; two projects on one machine collide on 15244, 17219 and 22022 (seen during testing).
- [ ] Decide whether `global.json` should use `rollForward: latestFeature`.
- [ ] Align `src/frontend/Dockerfile.local` (Node 22) with Node 24.
- [ ] Neutralize the remaining "NETrock" prose in docs and `.claude/` files that survive init.
- [ ] Update code comments that mention "the init scripts": `routes.test.ts`, `audit.test.ts`, `DataProtectionRegistrationTests.cs`, `ServiceCollectionExtensions.cs`.
- [ ] #621 items 2 and 3 are untouched.
