---
description: Template repo only - verify a change in the real running app by instantiating the template in a feature worktree, seeding users and roles, capturing screenshots with a layout audit, then reverting every init artifact. Use when a change needs runtime or visual verification (UI, auth flows, permissions, seeding). Removed by init.sh: other files may reference it only behind an existence check ("while `.claude/skills/init-verify/` exists").
---

The template in placeholder form (`MyProject`, `{INIT_*}` values) cannot run the stack; a throwaway instantiation can. Nothing from the instantiation may reach a commit. `/polish-ui` step 5 runs inside this loop.

Only `init.sh` is exercised here. `init.ps1` changes need their own check (CI `init-scripts.yml` or a Windows run).

## Loop

Keep `$S` (a scratch dir outside the repo) for everything that must survive the revert: state files, the copied scripts, screenshots. Shell state does not persist between commands, so write values to files.

1. **Guard.** Refuse to run in the main worktree or on the default branch: `git rev-parse --git-dir` must differ from `git rev-parse --git-common-dir`, and `git branch --show-current` must be empty (detached) or not the default branch (`git symbolic-ref --short refs/remotes/origin/HEAD`, minus the `origin/` prefix). A throwaway detached worktree (`git worktree add --detach <path> HEAD`) is the safest host: it only gets committed content.
2. **Commit first.** The revert destroys uncommitted work. `git rev-parse HEAD > $S/pre-init-sha`. Init enforces this too: it refuses to run on a tree with uncommitted changes (ignored files are fine).
3. **Pick a free name and base port.** The default base is 13000; init checks the range and suggests a free base when it is busy. The stack uses base..base+10 (frontend base, Aspire dashboard +1, API base+2, pgAdmin +3, Postgres +4, RustFS +5/+6, Mailpit +7/+8, Aspire OTLP +9 and resource service +10). Check every one is free (`lsof -nP -iTCP:<port> -sTCP:LISTEN`), and that `docker volume ls -q` has no `<slug>-<installation-id>-db-data` / `<slug>-<installation-id>-rustfs-data` (slug = kebab-case name, `SetupCheck` -> `setup-check`). Never reuse another session's ports, containers or volumes.
4. **Snapshot.** `docker ps -aq > $S/containers.before; docker volume ls -q > $S/volumes.before`.
5. **Copy the scripts out.** init.sh deletes `.claude/skills/init-verify` (TEMPLATE_DIRS): `cp -R .claude/skills/init-verify/scripts $S/iv`.
6. **Instantiate.** `./init.sh --name <Name> --port <base> --yes --no-commit --no-build --no-aspire`. Never `--no-migration`: the template ships no migrations and the Initial migration is what lets the stack run (init builds WebApi for it even with `--no-build`). If init fails, it rolls the tree back to the pre-init commit by itself and prints the log path. No `src/frontend/.env.local` is created or needed: the AppHost injects `API_URL` and the Turnstile test key.
7. **Run.** `dotnet run --project src/backend/<Name>.AppHost` in the background, log to `$S`. Aspire installs the frontend packages itself (`WithPnpm`). Probe `http://localhost:<base>` and `http://localhost:<base+2>/health` until they answer; do not assume. Seeded login: `superuser@test.com` / `Superuser123!` (init.sh defaults), the only account, role Superuser.
8. **Seed.** `node $S/iv/seed.mjs --api http://localhost:<base+2> --out $S/ids.json`. It registers users through `/api/auth/register` (Turnstile test token), verifies their email as the superuser, creates custom roles with permissions and assigns roles. Default fixture: two Admins, `support@test.com` (Support, rank 120, users.view), `manager@test.com` (RoleManager, rank 150, roles.view/manage + users.view/assign_roles), two plain users, `unverified@test.com`; password `Password123!`. Override with `--fixture f.json` (same shape as `DEFAULT_FIXTURE`). Safe to re-run: existing users, roles, verifications and assignments are skipped (a rank or description change in the fixture is not applied to an existing role). Exit code 1 means a step failed; it retries 429s using `Retry-After`.
9. **Capture.** Install Playwright outside the repo once: `npm i --prefix $S/pw playwright && npx --prefix $S/pw playwright install chromium`. Write a plan (see the header of `scripts/shots.mjs`) and run `node $S/iv/shots.mjs --fe http://localhost:<base> --api http://localhost:<base+2> --plan plan.json --out $S/shots --playwright $S/pw`. Open the PNGs; `report.json` lists per shot the final path (`redirected` for guard redirects), `lang`, `dark`, `coarse` (touch emulation, default for widths under 1024), horizontal overflow, <44px targets in `<main>`, and console errors. Cover the breakpoints in `.claude/rules/frontend.md`, both themes, both locales, and every role the change affects.
10. **Preview fixes cheaply.** Small fixes may be edited in the instantiated tree to preview live. They are throwaway; the real fix goes into the template form afterwards.
11. **Teardown**, in this order:
    - Stop the AppHost: SIGTERM this worktree's `aspire run` (`pkill -TERM -f "aspire run --project $PWD/"`); SIGINT to a backgrounded run was ignored. Within seconds Aspire removes its session containers and anonymous volumes. Confirm nothing listens on base..base+10 and no process path contains the worktree.
    - Before reverting the generated Web API project, run `dotnet user-secrets clear --project src/backend/<Name>.WebApi` only for this throwaway initialization. Check its UserSecretsId is the fresh one from this run. Never clear a shared project or the user’s own development store.
    - `git reset --hard "$(cat $S/pre-init-sha)"`. The project hook blocks a bare `git reset --hard`; always pass the target.
    - `git ls-files --others --exclude-standard`: check it lists only instantiation files, then `rm` them (the hook blocks `git clean`).
    - Gitignored `bin`/`obj` of the renamed projects are invisible to that listing: `rm -rf src/backend/<Name>.* src/backend/tests/<Name>.*`, then `find src/backend -type d -empty -delete`.
    - `git status --porcelain --ignored` must then show nothing init-related (`node_modules`, `.svelte-kit`, `src/lib/paraglide`, `project.inlang/cache` are ordinary dev output).
    - Remove the named volumes, which outlive the AppHost, by exact name: `docker volume rm <slug>-<installation-id>-db-data <slug>-<installation-id>-rustfs-data`. Diff `docker ps -aq` / `docker volume ls -q` against the snapshot for leftovers; other sessions create containers and volumes concurrently, so remove only what is clearly this AppHost's (Aspire names containers `<resource>-<random>`: `db-`, `pgadmin-`, `storage-`, `mailpit-`).
    - A throwaway worktree is then removed with `git worktree remove --force <path>`.
12. **Apply findings** to the template files, commit, and repeat the loop if the fix needs visual confirmation.

For changes to schema or seeding, also upgrade from the previous release tag on real Postgres and boot twice: the second boot must change nothing.

## Rehearse an additive database upgrade

Run `.claude/skills/init-verify/scripts/upgrade-verify.sh --from v2.6.3 --to HEAD` from the template root. Use trusted commits only. The script runs both versions of init and their build tooling. It requires the release tag, Docker, the .NET SDK, Node and pnpm. Both refs default to the values shown. Add `--evidence <new-directory>` to retain generated migration code, upgrade SQL, synthetic row fingerprints, stored grants and schema dumps. The init workflow runs the rehearsal on relevant changes.

The script initializes two private exports with the same application name. It saves fresh installation SQL before moving the old migration history into the candidate and generating the upgrade from the old snapshot. A disposable PostgreSQL 18 container with networking disabled runs the following checks.

1. Populate the release schema with synthetic accounts, role claims, invitations, 2FA, audit, jobs, refresh tokens and assistant data. Run the release database initializer and require unchanged data and grants before backup.
2. Apply the upgrade. Require only new tables and indexes, no model drift, unchanged existing rows and grants, and empty new tables. Compare the upgraded schema with a fresh installation.
3. Restore the backup separately, compare the original data and migration history, and repeat the upgrade.
4. For candidates with the directory policy installer, apply it as a non-superuser table owner to the fresh, upgraded and restored databases. Compare the protected schemas and verify existing rows are unchanged.
5. Run the candidate database initializer twice against the upgrade. Each run must preserve the fixture fingerprints and grants. The temporary entry point uses production persistence and Identity registrations, no configured seed users, and the .NET 10 ASP.NET runtime image sharing only the isolated PostgreSQL network namespace. It starts no HTTP listener or jobs. Docker needs read access to the private build output under the temporary directory. These runs use the disposable database superuser to check stored data and grants. They do not verify runtime database privileges or external configuration.
6. Flag changes in the role defaults, role rank rules and permission catalog for review. Unchanged stored grants alone cannot prove unchanged effective access.

The script isolates home, user secrets, Git config and temporary files. NuGet packages and Docker images can remain cached. Cleanup removes only the private exports and disposable database resources.

This verifies stored data. It does not exercise sign-in, decryption, authorization, Hangfire queues, backfill, activation or the startup seeder. The two real application boots above remain necessary even if all SQL comparisons pass. Rehearse data transformations and verify effective access separately before changing the additive migration gate.

## Traps

- Auth cookies are `__Secure-ACCESS-TOKEN` / `__Secure-REFRESH-TOKEN` with the Secure flag. Browsers send them to `http://localhost`; scripted clients (Python cookiejar, curl cookie jars, a plain Playwright form login) do not, so every page answers 303 to `/login`. `shots.mjs` logs in through `/api/auth/login?useCookies=true` and injects the cookies with `secure: true`; for curl, copy the Cookie header by hand or use the bearer token.
- Playwright MCP is flaky here (a tab stops receiving clicks while fill still works; the connection can drop). Use `shots.mjs` or a Playwright script; for access checks, the API plus curl page guards (303 to `/dashboard` for pages the role cannot open) are enough.
- Locale is the `PARAGLIDE_LOCALE` cookie, theme the `theme` localStorage key. The app shell scrolls inside a container, so `fullPage` captures miss content: use a tall viewport.
- Aspire 17: `dotnet run` on the AppHost hands off to `aspire run`, fetched through `dnx aspire.cli@<version>` (no global install needed; `ASPIRE_SUPPRESS_CLI_RUN_HOOK=1` disables the hand-off). The orchestrator (DCP) runs as a separate process tree (parent pid 1), so stop the stack through `aspire run`, not by killing `dotnet run`. `<Name>.AppHost/aspire.config.json` is tracked (renamed by init); a run creates no new files in the repo.
- The Aspire dashboard (`https://localhost:<base+1>`), OTLP (+9) and resource service (+10) ports are written into `src/backend/<Name>.AppHost/Properties/launchSettings.json` by init, so instances on base ports at least 11 apart run side by side.

## Evidence

Commit the meaningful screenshots under `docs/sessions/assets/<date>-<topic>/` and embed them in the PR description with SHA-pinned raw URLs (`https://raw.githubusercontent.com/<owner>/<repo>/<full-sha>/docs/sessions/assets/...`) so they survive branch deletion after squash-merge.
