# Claude Code Setup

Why the agentic tooling in this repo is shaped the way it is. The rules themselves live in `CLAUDE.md` and `.claude/rules/`; this file is for humans changing the setup.

## First run

1. Open Claude Code in the repo root and accept the workspace trust dialog.
2. Plugins: the project pins the official LSP plugins (`csharp-lsp`, `typescript-lsp`) and vendor skill packs registered through `extraKnownMarketplaces`: `dotnet-aspnetcore`, `dotnet-data`, `dotnet-test` (dotnet/skills), `aspire` (microsoft/aspire-skills) and `svelte` (sveltejs/ai-tools). Official plugins prompt once; install vendor ones with `/plugin install <name>@<marketplace>`. Everything works without them, because the project rules and skills are local.
   - Trust note: the vendor marketplaces track their upstream repos, so their content changes over time, and their skills inject instructions into your sessions. They are first-party vendor repos, but review what you install. Opt out per plugin with `"<plugin>@<marketplace>": false` under `enabledPlugins` in `settings.local.json`.
3. Approve the project MCP server in `.mcp.json` (Playwright, pinned to an exact version, for browser checks of frontend changes). The `svelte` plugin adds the Svelte MCP and LSP for `.svelte` files. Playwright MCP input is flaky in long sessions; prefer a Playwright script (`playwright-cli`, or `.claude/skills/init-verify/scripts/shots.mjs` in the template).
4. Optional: copy `settings.local.json.example` to `settings.local.json` (gitignored) for personal permission additions and plugin opt-outs. Personal additions never go in `settings.json`.

## Loading model

| Piece | Loaded | Why |
|---|---|---|
| `CLAUDE.md` | Always | Hard rules, working model, verification commands. Kept small because it is in every context |
| `rules/{backend,frontend,infra}.md` | When a file matching their `paths:` is read or written | Conventions and traps cost nothing until the stack is touched |
| `agents/*.md` | On delegation | One `engineer` implements, five reviewers audit read-only, `tech-writer` writes or reviews docs |
| `skills/*` | Via `/name`, or when the description matches the task | Multi-file procedures and their couplings |
| `workflows/ship-pr.js` | Via the Workflow tool | Implement, parallel review, verify findings, fix, final check |
| `hooks/*.mjs` | Lifecycle events wired in `settings.json` | Guardrails that hold regardless of instructions |

Observed behaviour this design relies on (canary runs, 2026-12):

- Path-scoped rules reach subagents too, on a Read or on a Write of a new matching file, so agents need no convention preloads. Only `security-reviewer` preloads a skill (`security-conventions`).
- A session rooted in the main checkout that reads files in a sibling worktree gets no rules from that worktree, which is why `CLAUDE.md` tells such sessions to read the worktree's `CLAUDE.md` and rules, and why `ship-pr.js` names them in every prompt.
- Skills are cited by slash name and path, because subagents and workflow agents may lack the Skill tool and read the file instead.
- Agents use `model: inherit`. Pinning a smaller model silently downgrades consumers of the template.

## Hooks

| Hook | Event | Behaviour |
|---|---|---|
| `session-start.mjs` | SessionStart (startup) | Checks .NET SDK, pnpm, frontend `node_modules`, `dotnet-ef` (local tool manifest) and Docker in parallel; prints only what is missing, with the fix |
| `validate-bash.mjs` | PreToolUse (Bash) | Blocks destructive commands: force pushes and pushes to the default branch, bare `reset --hard`, `git clean -f`, branch and stash deletion, `rm -r` of `/`, `~`, `..` and similar, `npm install`, `compose down -v`, docker prunes, curl piped to a shell |
| `auto-format.mjs` | PostToolUse (Write/Edit, async) | Prettier for frontend files. C# is formatted by `dotnet format`, which the CLAUDE.md verification and CI check |
| `stop-quality-gate.mjs` | Stop | Blocks finishing once per dirty-file set while changes are uncommitted; warns when on the default branch |

- `lib/repo.mjs` roots each hook at the git worktree of the payload `cwd` (or the edited file) when it belongs to this repository, else `$CLAUDE_PROJECT_DIR`. A worktree session is checked against its own tree, and files from other repositories are never formatted.
- The stop gate checks one tree: the session's cwd. Work done only through `git -C <worktree>` or absolute paths is not seen; start the session in the worktree (or use EnterWorktree) to get the gate there. It blocks at most once per dirty-file set and never loops; delete `claude-stop-gate-<session>` in the OS temp dir to re-arm it.
- `validate-bash.mjs` matches quoted text on purpose, so `bash -c`, `eval` and heredoc wrappers cannot hide a command. The cost is accepted false positives such as a commit message that quotes a blocked command. Tests: `node --test '.claude/hooks/*.test.mjs'` (the glob form, so the helper modules in `hooks/lib/` are not run as tests).

## Permissions

`settings.json` pre-approves the routine toolchain and denies destructive operations. Permissions are the hard gate in default mode; `validate-bash.mjs` overlaps on purpose, with clearer messages and patterns permission globs cannot express, and it also runs in bypassPermissions mode.

- **Agent tool lists:** reviewer `tools:` such as `Bash(git diff*)` restrict only in default mode; bypassPermissions ignores them, so each reviewer body also states it is read-only.
- **git:** worktree, symbolic-ref, `config --get` and merge-base are allowed for worktree and default-branch detection. Pushes to main/master in every form (force, `+refspec`, `:main`, `HEAD:main`, `-u`/`--set-upstream origin main`) are denied.
- **docker:** `build`, `info`, `ps`, `images`, `logs`, `volume ls`, `stop`, `port`, `inspect` and the read-only compose verbs plus `compose down` are allowed. `docker run`, `docker rm`, `docker volume rm`, `compose up`, `compose run` and `./init.sh` prompt. Denied: `--privileged`, host-root and home mounts (`-v /`, `--volume /`, `--mount` bind), compose run volume mounts, `build`/`buildx` `--output` (arbitrary host writes), `compose down -v` and system/volume prune. `docker build` stays allowed as the devops verify step, but it runs a Dockerfile's `RUN` steps: treat untrusted Dockerfiles like untrusted scripts.
- **gh api:** only explicit `--method GET` calls plus the issue sub-issues POST are allowed; `secrets`, `keys` and `hooks` paths and every DELETE are denied. Pass `--method GET` explicitly or the call prompts.
- **Secrets:** Read is denied for `.env`, `.env.local`, `.env.production`, `.env.development`, `.env.staging`, `.env.*.local`, `*.pem` and `*.key`. `.env.example` and `.env.test` stay editable. `appsettings.Development.json` is deliberately not denied: it is tracked template config with no real secrets, and skills edit it.
- **File denies:** file-editing tools honour `Edit(...)` rules; `Write(...)` rules are ignored by file checks, so every `Write` deny has an `Edit` twin (`.env`, `pnpm-lock.yaml`, which only pnpm writes).
- **Defence in depth:** the PowerShell/cmd patterns (`Remove-Item -Recurse`, `rd /s`, `iex`) and compound-operator patterns (`git checkout master && git merge`) rarely match a real command; they stay as cheap extra coverage.
- **Attribution:** `attribution.commit` and `attribution.pr` are empty and `sessionUrl` is false, which is what keeps `Co-Authored-By` lines and session links out of commits and PRs.
