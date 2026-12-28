# Initialization

> Back to [README](../README.md) · Related: [Troubleshooting](troubleshooting.md) · [Development](development.md)

`init.sh` (macOS, Linux) and `init.ps1` (Windows PowerShell 5.1 and PowerShell 7) turn the NETrock template into your own project. They take the same options, run the same steps and print the same messages. This page is template-only: init deletes it together with the scripts.

## Contents

- [Run Init](#run-init)
- [What Init Does](#what-init-does)
- [What Init Keeps](#what-init-keeps)
- [Options](#options)
- [Input Rules](#input-rules)
- [Dev Superuser](#dev-superuser)
- [After Init](#after-init)
- [Failures and Rollback](#failures-and-rollback)
- [Exit Codes](#exit-codes)
- [CI and Scripted Runs](#ci-and-scripted-runs)
- [Troubleshooting](#troubleshooting)

---

## Run Init

From the template root (the folder that contains `init.sh`):

```bash
./init.sh                       # macOS / Linux
```

```powershell
.\init.ps1                      # Windows
```

Init checks the prerequisites, asks for the project name, base port, dev superuser email and password (Enter keeps the default) and the workspace mode, prints the plan, and asks `Proceed? [Y/n]`. Nothing changes before you confirm.

The workspace prompt defaults to **Single workspace** (`1`, or Enter). Choose **Multiple workspaces** (`2`) to support separate memberships and invitations per workspace from the first start. The plan, the summary and the retry command show the choice.

Unattended, with flags and defaults only:

```bash
./init.sh --name Acme --yes
```

```powershell
.\init.ps1 -Name Acme -Yes
```

To see the plan without changing anything, add `--dry-run` (`-DryRun`):

```bash
./init.sh --name Acme --port 14000 --dry-run
```

A dry run runs the checks, prints the plan with every rename, edited file and cleanup path, writes no log and exits 0. Without a terminal it needs `--name`.

### Workspace mode

Unattended runs keep a single workspace unless you add `--multitenancy` (`-Multitenancy`):

```bash
./init.sh --name MyApp --port 14000 --multitenancy --yes
```

```powershell
.\init.ps1 -Name MyApp -Port 14000 -Multitenancy -Yes
```

Multiple workspaces add `"DatabasePreparation": { "InitializeMultipleWorkspaces": true }` to `src/backend/<Name>.AppHost/appsettings.json`. The AppHost passes it to database preparation on every launch, so it survives init exiting, `--no-aspire` and a new shell. It is the existing first-preparation setting and needs no environment variable or machine-wide setting. Preparation creates one pending workspace in a new, empty database and leaves the mode of an existing installation unchanged. If the opt-in conflicts with an existing single-workspace installation, preparation fails and the API stays offline. Remove the conflicting setting and rerun preparation. Schema migrations may already have run. The single-workspace default writes nothing, so the AppHost behaves as before. The generated README describes the selected mode. See [multiple workspaces](enable-multiple-workspaces.md).

### Before you run it

| Requirement | Why |
|---|---|
| Clean working tree (`git status` shows nothing; ignored files are fine) | Rollback resets to the commit you start from |
| `git config user.name` and `user.email` set | Init commits the result |
| Template folder is not inside another git repository | Rollback must only touch this folder |
| .NET SDK matching `global.json`, Node.js 26+, pnpm via corepack (`npm install -g corepack && corepack enable`) | Build, migration and tests run during init |
| Docker | Only to run the app afterwards; init warns if it is missing |

A ZIP download without `.git` works: init creates a repository and a baseline commit (`chore: import NETrock template`) first, so rollback has something to return to.

---

## What Init Does

| Step | Runs when |
|---|---|
| Creating a git baseline commit | No repository, or a repository without commits |
| Replacing template identity files | Always. Copies `.init/overlay/` (README, SECURITY, CONTRIBUTING, issue templates) and deletes `.github/FUNDING.yml` and `CODE_OF_CONDUCT.md` |
| Renaming MyProject to `<Name>` | The name is not `MyProject`. Renames file contents and paths |
| Configuring ports, slug and secrets | Always. Writes ports, the kebab-case slug, a local database password, the WebApi User Secrets ID and the workspace mode (AppHost settings and both READMEs) |
| Seeding the dev superuser | Always. Writes the email and password into `appsettings.Development.json` |
| Restoring .NET tools | No `--no-migration` |
| Restoring packages | The build runs |
| Building the solution (Release) | No `--no-build`, or the migration runs |
| Creating the initial migration | No `--no-migration` |
| Running the tests | No `--no-build` |
| Verifying the result | Always. Fails if any `{INIT_` placeholder or stale `MyProject` reference remains |
| Removing template files | Always. Removes only the listed template files and empty directories. See [what stays](#what-init-keeps) |
| Committing | No `--no-commit`. One commit: `chore: initialize <Name> from the NETrock template` |

Steps that will not run are not numbered and are listed under `Skipped` in the plan. Init makes no intermediate commits. Command output goes to a log file in the OS temp folder (`netrock-init-<yyyyMMdd-HHmmss>.log`), never into the project; the path is printed when execution starts and on failure.

After successful initialization, the scripts store independent development keys for `Authentication:Jwt:Key`, `Authentication:ExternalProviders:EncryptionKey` and `Assistant:EncryptionKey` in the WebApi .NET User Secrets store. They enable assistant setup and leave chat off. If the SDK or store is unavailable, init warns, local sign-in uses the sample Development keys and the assistant stays disabled. See [local assistant setup](assistant.md#local-development).

At the end, init prints the URLs and the dev login. In an interactive terminal it offers to start the app (`dotnet run --project src/backend/<Name>.AppHost`) unless you pass `--no-aspire`.

---

## What Init Keeps

New applications get project and frontend READMEs with the selected workspace mode. The design spec keeps layout, interaction and accessibility checks. Generate fresh screenshots with the [workspace browser checks](../src/frontend/README.md#workspace-browser-checks). The security guide keeps deployment gates and verification steps. Collect evidence for your own release. Upstream test results cannot establish the safety of a customized application.

The dry run lists replacements, early identity removals and final cleanup separately. Both scripts verify the application before removing their own files. The [cleanup list](../.init/cleanup.txt) names individual upstream captures, the interactive study, dated notes and assets, bootstrap tools and template workflows. Other files in those directories stay in place. Init still renames and configures project text throughout the tree. Use it only on a fresh copy. The migration step no longer empties `Persistence/Migrations`. If it already contains migration source files, preflight stops before making changes. Use `--no-migration` or `-NoMigration` to skip generation on a fresh template with its own migrations.

- Keep `LICENSE`, the static icons and web manifest, design tokens, translations, test fixtures and application workflows.
- Keep the EF tool manifest, generated migrations, database preparation, every file in `src/backend/database/` and the [PostgreSQL test runner](development.md#real-postgresql-tests). Preparation and tests use the row security installers and verifiers. Operators may need [ownership transfer](owner-transfer.md), [legacy lock reconciliation](legacy-lock-reconciliation.md), [cutover](workspace-cutover.md), [offline recovery](offline-operator-recovery.md) or the [multiple-workspace transition](enable-multiple-workspaces.md). A fresh installation does not need legacy cutover.
- The upstream rehearsal scripts under `.claude/skills/init-verify/` depend on template revisions, synthetic upgrade data and the initializer itself. The application keeps its own fixtures and the operational procedures. Use the matching template revision separately to reproduce upstream rehearsals.

**Existing projects** should never rerun init. On a review branch, compare your files with a disposable copy generated from the same template revision and workspace mode. Check local changes and search for each asset name in docs, source, scripts and workflows before removing a matching capture. Port useful instructions manually. Review the diff, check links and run builds and tests with disposable data. Keep migration history, SQL, licensing and local customizations intact.

---

## Options

| bash | PowerShell | Default | Meaning |
|---|---|---|---|
| `-n`, `--name <Name>` | `-Name`, `-n` | prompted | Project name in PascalCase. Required with `--yes` |
| `-p`, `--port <port>` | `-Port`, `-p` | `13000` | Base port; the stack uses base to base + 10 |
| `-e`, `--email <email>` | `-Email`, `-e` | `superuser@test.com` | Dev superuser email (also the login username) |
| `--password <pw>` | `-Password` | `Superuser123!` | Dev superuser password. Prefer `NETROCK_INIT_PASSWORD` |
| `--multitenancy` | `-Multitenancy` | single workspace (prompted) | Start with multiple workspaces. See [Workspace mode](#workspace-mode) |
| `-y`, `--yes` | `-Yes`, `-y` | off | No prompts; flags and defaults only. Never starts the app |
| `--dry-run` | `-DryRun` | off | Checks and plan only; changes nothing |
| `--no-migration` | `-NoMigration` | off | Skip tool restore and the initial migration |
| `--no-build` | `-NoBuild` | off | Skip the tests. The build still runs when the migration runs |
| `--no-commit` | `-NoCommit` | off | Leave the changes uncommitted and unstaged |
| `--no-aspire` | `-NoAspire` | off | Do not offer to start the app at the end |
| `--keep-on-failure` | `-KeepOnFailure` | off | On failure, keep the half-initialized tree instead of rolling back |
| `-h`, `--help` | `-Help`, `-h` | off | Print help and exit |

bash also accepts `--name=Acme`. PowerShell takes no positional arguments: `.\init.ps1 Acme` is rejected with a hint to use `-Name Acme`. GNU spellings in PowerShell (`--yes`) are rejected with the PowerShell name.

| Environment variable | Effect |
|---|---|
| `NETROCK_INIT_PASSWORD` | Dev superuser password. Precedence: `--password`, then this variable, then the prompt, then the default. Empty counts as unset |
| `NO_COLOR`, `CI` | Plain output: no colors, no live timers |

---

## Input Rules

| Input | Rule |
|---|---|
| Name | Starts with an uppercase letter, letters and digits only (`Acme`, `InvoiceHub`), at most 32 characters. Rejected: case variants of `MyProject` (such as `Myproject`) and `Program`, `Result`, `Task`, `Guid`, `Options`, `Serilog`, which break the build |
| Port | Whole number from 1024 to 65525, no leading zeros. Base to base + 10 must be free |
| Email | `name@example.com` using letters, digits and `. _ + -`, at most 255 characters |
| Password | 6 to 255 characters, at least one lowercase letter, one uppercase letter and one digit, no control characters |

The slug is the name in kebab-case (`InvoiceHub` gives `invoice-hub`). It names the storage bucket and prefixes the Docker volumes. PostgreSQL and RustFS volume names also include a random installation ID. Restarting the same project reuses its data. Initializing another project with the same name creates separate volumes, keeping each database with its own migrations and encryption key. Port offsets are listed in [Development](development.md#services-and-ports).

An invalid value from a flag or environment variable exits 2. An invalid answer at a prompt is re-asked.

---

## Dev Superuser

Init seeds one Superuser, the platform operator, into `Seed:Users` in `src/backend/<Name>.WebApi/appsettings.Development.json`. It exists for local development only: never reuse these credentials anywhere else, and see [Before You Ship](before-you-ship.md) for bootstrapping an operator in production.

The plan and summary show the password only when it is the default. For a custom password, prefer `NETROCK_INIT_PASSWORD` over `--password`. Init never writes the email, the password or the generated secrets to the log.

---

## After Init

```bash
dotnet run --project src/backend/<Name>.AppHost
```

Aspire injects `API_URL` and Cloudflare's always-pass Turnstile test key into the frontend, so init no longer creates `src/frontend/.env.local` and a fresh clone of your initialized repository runs without it. You only need `.env.local` to run `pnpm dev` without Aspire:

```bash
cp src/frontend/.env.example src/frontend/.env.local
```

The Aspire dashboard sign-in link is printed in the console.

---

## Failures and Rollback

When a step fails or you press Ctrl+C, init prints the last 30 lines of output, the failed command and the log path, then rolls back automatically:

1. Resets to the commit you started from (`git reset --hard <sha>`)
2. Removes untracked files init created
3. Removes `bin`/`obj` leftovers inside renamed project folders

It then prints `Rolled back: the project is exactly as it was before init` and the command to retry with the same values. A second Ctrl+C during rollback is ignored. In a ZIP download, the repository and baseline commit are kept, so a rerun works the same way.

With `--keep-on-failure`, init leaves the half-initialized tree for inspection and prints the commands to roll back by hand:

```bash
git reset --hard <sha>
git clean -fd
rm -rf src/backend/<Name>.* src/backend/tests/<Name>.*
```

On Windows the last command is `Remove-Item -Recurse -Force src/backend/<Name>.*, src/backend/tests/<Name>.*`. Init refuses to run again until the tree is clean.

The commit is the only step without rollback. If `git commit` fails (for example a locked signing key), the project is initialized but not committed; fix the cause and run the two commands init prints:

```bash
git add -A
git commit -m "chore: initialize <Name> from the NETrock template"
```

---

## Exit Codes

| Code | Meaning | Changes |
|---|---|---|
| 0 | Success, help or dry run | |
| 1 | Internal error | Rolled back, if execution had started |
| 2 | Usage error (unknown option, invalid value, no terminal without `--yes`, input ended) | None |
| 3 | Preflight failed (missing tool, dirty tree, nested repository, busy ports, already initialized) | None |
| 4 | Aborted at `Proceed?` | None |
| 5 | File changes failed | Rolled back |
| 6 | Restore failed | Rolled back |
| 7 | Build failed | Rolled back |
| 8 | Migration failed | Rolled back |
| 9 | Tests failed | Rolled back |
| 10 | Placeholders or stale `MyProject` references remain | Rolled back |
| 11 | Git commit failed | Baseline step: the repository init created is removed. Final commit: no rollback |
| 130 | Interrupted | Rolled back, unless the commit had started |

With `--keep-on-failure`, "Rolled back" becomes "kept as is".

---

## CI and Scripted Runs

Template CI runs the [Playwright smoke tests](../src/frontend/README.md#end-to-end-smoke-tests) on separate disposable stacks for the single-workspace default and the `--multitenancy` opt-in. Initialized projects run once with their existing settings.

Without a terminal, init never prompts. Pass `--yes` and `--name`, or it exits 2:

```bash
NETROCK_INIT_PASSWORD='Str0ng-dev-pass' ./init.sh --name Acme --port 14000 --yes --no-aspire
```

```powershell
$env:NETROCK_INIT_PASSWORD = 'Str0ng-dev-pass'; .\init.ps1 -Name Acme -Port 14000 -Yes -NoAspire
```

Output is plain (no colors, no carriage returns) when stdout is redirected or `NO_COLOR` or `CI` is set. Set `git config user.name` and `user.email` first: CI runners usually have no git identity.

---

## Troubleshooting

### Permission denied running `init.sh`

**Cause:** The execute bit was lost, for example by an archive tool.

**Fix:**

```bash
chmod +x init.sh
./init.sh
```

`init.sh` supports macOS and Linux. On Windows, use `init.ps1`.

### PowerShell execution policy blocks `init.ps1`

**Cause:** Windows defaults to a `Restricted` execution policy that prevents running `.ps1` scripts.

**Fix:** Bypass it for this session only:

```powershell
Set-ExecutionPolicy -Scope Process Bypass
.\init.ps1
```

Or for one run: `powershell -ExecutionPolicy Bypass -File .\init.ps1` (Windows PowerShell 5.1) or `pwsh -ExecutionPolicy Bypass -File .\init.ps1` (PowerShell 7).

### `init.ps1 is not digitally signed` after downloading a ZIP

**Cause:** Files extracted from a downloaded ZIP carry the Mark of the Web, so `RemoteSigned` refuses to run them. Cloning with git does not set this mark.

**Fix:**

```powershell
Unblock-File .\init.ps1
.\init.ps1
```

### `No interactive terminal`

**Cause:** Input is piped or redirected (CI, `echo | ./init.sh`, some remoting hosts), so init cannot prompt. It exits 2 instead of waiting.

**Fix:** Pass the values as flags: `./init.sh --name Acme --yes` (`.\init.ps1 -Name Acme -Yes`). See [CI and Scripted Runs](#ci-and-scripted-runs).

### Project name rejected

**Cause:** The name breaks one of the [input rules](#input-rules): not PascalCase (`my-app`, `todo_app`, `123App`), longer than 32 characters, a case variant of `MyProject`, or a reserved name such as `Task` that would not compile.

**Fix:** Pick a different name, for example `AcmeApp` instead of `Task`.

### `Ports in use`

**Cause:** Something listens on one of the ports from base to base + 10 (another project, a dev server, a database).

**Fix:** Stop it, or use the base port init suggests: `./init.sh --port 14000`. To find the process:

```bash
lsof -i :13000                    # macOS / Linux
netstat -ano | findstr :13000     # Windows
```

### `Working tree has uncommitted changes`

**Cause:** Init requires a clean tree so rollback restores exactly what you had.

**Fix:** Commit or stash the changes (`git stash -u`). If an earlier run stopped with `--keep-on-failure`, run the rollback commands it printed.

### `This project is already initialized`

**Cause:** No `{INIT_` placeholders are left, so there is nothing to do. If an earlier run reported "initialized but not committed", commit it with the two commands from [Failures and Rollback](#failures-and-rollback).

### `dotnet-ef` not found or `Restoring .NET tools` fails

**Cause:** `.config/dotnet-tools.json` is missing or the EF Core CLI tool cannot be restored (for example no network access to nuget.org).

**Fix:** Restore the manifest from the template and try the restore yourself:

```bash
git checkout -- .config/dotnet-tools.json
dotnet tool restore --configfile src/backend/nuget.config
```

Or skip the migration with `--no-migration` (`-NoMigration`) and create it later as described in [Development](development.md#database-migrations).

### .NET SDK not found

**Cause:** No installed SDK matches the major version and minimum in `global.json`.

**Fix:** Install the SDK from the link init prints, then check with `dotnet --list-sdks`.
