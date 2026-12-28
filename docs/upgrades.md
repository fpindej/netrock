# Upgrading an Initialized App

> **Covers:** adopting fixes and features from a later NETrock release in an app that has been initialized, renamed and customized. **Read this if:** your app started from NETrock and you want to bring in later template changes without overwriting your own code.

**TL;DR**
- Record the template release, commit and init options without secrets. If the record is missing, recover the baseline from git history or compare against release tags.
- Compare two clean releases initialized with the same name and options. Normalize generated secrets and ignore generated migration timestamps before reading the diff.
- Apply the reviewed changes on a branch with `git apply --reject`, then resolve each rejected hunk by hand. Never re-run init or copy the template over your app.
- Rehearse the upgrade with synthetic data, including a custom endpoint, a UI change, your own migration and a conflicting edit. Test migration order, rollback, regenerated clients, dependencies and configuration.
- The workflow is manual and does not depend on the feature generator. Automation candidates are listed at the end.

## Contents

- [Record Provenance](#record-provenance)
- [Compare Two Clean Releases](#compare-two-clean-releases)
- [Apply the Upgrade on a Branch](#apply-the-upgrade-on-a-branch)
- [Handle Migrations and Compatibility](#handle-migrations-and-compatibility)
- [Update Configuration, Dependencies and Clients](#update-configuration-dependencies-and-clients)
- [Rehearse with Synthetic Data](#rehearse-with-synthetic-data)
- [Rollback](#rollback)
- [Worked Example](#worked-example)
- [Release-Notes Checklist for Maintainers](#release-notes-checklist-for-maintainers)
- [Safe to Automate](#safe-to-automate)

---

## Record Provenance

Keep a small, tracked, non-secret record of where the app started. Init removes `docs/initialization.md`, the scripts and `.init/`, and the initialized commit only says `chore: initialize <Name> from the NETrock template`. Without a record, later maintainers have to reconstruct the baseline.

Recommended convention: create `.netrock-provenance.json` at the repository root right after init. Init does not write it yet; add it by hand and commit it with your first post-init change:

```json
{
  "schemaVersion": 1,
  "template": "https://github.com/fpindej/netrock",
  "initialized": {
    "release": "v3.1.0",
    "commit": "4210edc3264c257f3ea9fdb751433d2b3f7e1db8",
    "date": "2026-12-28",
    "options": {
      "name": "Acme",
      "basePort": 14000,
      "workspaces": "single",
      "migration": true,
      "build": true
    }
  },
  "adopted": []
}
```

Record only what is needed to reproduce the clean comparison:

- The template release tag and full commit SHA.
- Initialization date, project name, base port, workspace mode, and whether init skipped migration or build.
- After adopting a release, append its tag, commit and date to `adopted`. Keep the original `initialized` entry.

Never record passwords, dev seed credentials, runtime database passwords, the User Secrets ID, JWT/OAuth/assistant keys or local connection strings. Do not commit `.env.local` or machine-specific paths.

### Fallback for existing apps

An app initialized before this convention can recover most of its baseline from its own repository:

```bash
# All commits from the beginning
git log --reverse --format='%H %as %s' | head -20

# Locate the init and template import commits
git log --all --grep='chore: initialize' --format='%H %as %s'
git log --all --grep='chore: import NETrock template' --format='%H %as %s'
```

For an app cloned from the template with git history intact:

- The parent of the `chore: initialize <Name> from the NETrock template` commit is the template baseline.
- Fetch template tags, then map that commit to a release:

```bash
git remote add netrock https://github.com/fpindej/netrock.git
git fetch netrock --tags
git describe --tags --always <init-commit>^
```

For a ZIP download, init created a root `chore: import NETrock template` commit with no template history. The commit date bounds the release. Match files such as `global.json`, `src/backend/Directory.Packages.props` and `src/frontend/package.json` against template tags, or compare a clean init of nearby tags with your first initialized commit.

Recover options without secrets:

| Option | Source |
|---|---|
| Project name | Solution and project names under `src/backend/` |
| Base port | `Ports:Frontend` in `src/backend/<Name>.AppHost/appsettings.json` |
| Workspaces | `DatabasePreparation:InitializeMultipleWorkspaces` in the same file; `true` means multiple, absent or `false` means single |
| Initial migration | Presence of `Initial` under `src/backend/<Name>.Infrastructure/Persistence/Migrations` shows whether init skipped `--no-migration` |
| Build or test skip | Usually only visible in history or logs; mark it as inferred if unknown |

Add `.netrock-provenance.json` once inferred and mark inferred fields in your upgrade notes. Do not guess a tag when the baseline is ambiguous; use the nearest release and record the uncertainty.

## Compare Two Clean Releases

Do not diff the template repository directly against your app: the template still contains `MyProject`, init placeholders and development defaults that your app renamed or changed. Compare two clean initialized copies instead, using the same name and options as your app.

```bash
mkdir -p /tmp/netrock-upgrade
git clone --branch <baseline-tag> --depth 1 https://github.com/fpindej/netrock.git /tmp/netrock-upgrade/base-src
git clone --branch <target-tag> --depth 1 https://github.com/fpindej/netrock.git /tmp/netrock-upgrade/target-src

(cd /tmp/netrock-upgrade/base-src && ./init.sh --name Acme --port 14000 --yes --no-aspire)
(cd /tmp/netrock-upgrade/target-src && ./init.sh --name Acme --port 14000 --yes --no-aspire)
cp -a /tmp/netrock-upgrade/base-src /tmp/netrock-upgrade/base
cp -a /tmp/netrock-upgrade/target-src /tmp/netrock-upgrade/target
```

Add `--multitenancy` if the app started with multiple workspaces, and keep any other original init options identical. PowerShell users can run `.\init.ps1 -Name Acme -Port 14000 -Yes -NoAspire`. The example uses illustrative v3.0.0 and v3.1.0 releases; substitute the pair you are comparing.

### Remove build output and normalize noise

Both initializations generate different local values. Normalize them to fixed placeholders in both copies before diffing:

1. Remove `.git` and ignored build output from the disposable copies:

   ```bash
   (cd /tmp/netrock-upgrade/base && git clean -fdX && rm -rf .git)
   (cd /tmp/netrock-upgrade/target && git clean -fdX && rm -rf .git)
   ```

2. Replace generated or local values in both copies:
   - `src/backend/<Name>.WebApi/<Name>.WebApi.csproj`: `UserSecretsId`.
   - `src/backend/<Name>.AppHost/appsettings.json`: `runtime-db-password` and any dev storage password you changed.
   - `src/backend/<Name>.AppHost/Program.cs`: volume names containing `<slug>-<12-char-id>-...`.
   - `src/backend/<Name>.WebApi/appsettings.Development.json`: runtime database password, seeded email and password if customized, local ports if changed.
   - `src/frontend/.env.local` and any other ignored local file: remove it; it is not part of the template.
3. Exclude or normalize `src/backend/<Name>.Infrastructure/Persistence/Migrations/`. Each init generates an `Initial` migration with a different timestamp and snapshot. Read schema changes from entity/configuration files and the release's upgrade notes, never by copying the initial migration.
4. Keep generated API types (`src/frontend/src/lib/api/v1.d.ts`) in the comparison: they show contract changes to review. You will regenerate the file after merging, not copy it.
5. Treat these values as noise: commit SHAs and dates, local ports if your app moved them, generated IDs, package restore output, logs, OS temp paths, and `.git` metadata.

List and read the meaningful diff:

```bash
cd /tmp/netrock-upgrade
git diff --no-index --stat base target
git diff --no-index base target > release.patch
```

The patch paths start with `a/base/...` and `b/target/...`, so `-p2` strips the disposable directory prefix when applying to the app root. Categorize the diff before applying anything:

| Category | Examples | Handling |
|---|---|---|
| Security and correctness | Auth, authorization, validation, race fixes | Read the linked PR or release note first; these usually apply even when the app is heavily customized |
| Schema | Entities, EF configuration, constraints | Generate a new migration in the app; follow [migrations and compatibility](#handle-migrations-and-compatibility) |
| API contract | Controllers, DTOs, validators, error codes, status codes | Merge, then regenerate clients and update app consumers |
| Frontend | Components, routes, messages, styles | Merge carefully around your UI changes; update every locale for new keys |
| Configuration and infrastructure | `appsettings*.json`, Aspire, Dockerfiles, workflows, scripts | Port only new required keys and behavior; keep your app's hosts, ports, secrets and deployment files |
| Dependencies | `Directory.Packages.props`, csproj files, `package.json`, lockfiles | Merge versions, keep app-only packages, restore and verify |
| Docs and agent setup | `CLAUDE.md`, `FILEMAP.md`, `.claude/`, `docs/` | Take fixes that affect your team; leave template-only release and init docs out |
| Noise | Initial migration timestamps, random IDs, dev passwords, bins and logs | Ignore and normalize as above |

Release notes and git log on the template repository are the fastest map to the intent behind each hunk:

```bash
git log --oneline --no-merges <baseline-tag>..<target-tag>
```

## Apply the Upgrade on a Branch

Start from a clean working tree on the app's default branch or current work branch, then create a dedicated branch and protect the current state:

```bash
git switch -c upgrade/netrock-v3.1.0
git tag pre-upgrade-netrock-v3.1.0
```

Review the patch and apply it in the app root:

```bash
git apply -p2 --stat /tmp/netrock-upgrade/release.patch
git apply -p2 --check /tmp/netrock-upgrade/release.patch
git apply -p2 --reject /tmp/netrock-upgrade/release.patch
```

`--check` is expected to fail when the app has custom edits in the same files. `--reject` applies the clean hunks and writes a `.rej` file for each rejected hunk:

```bash
git status --short
find . -name '*.rej' -print
```

If the template base blobs match your history, `git apply -p2 --3way` can mark conflicts in place instead. Either way, resolve every rejection by reading the app's code, the template's new code and the release note. Keep both the app's intent and the upstream fix, then delete the `.rej` files. Do not choose "ours" or "theirs" wholesale, and do not replace an app file just because the template version looks newer.

For a large release, apply in reviewed batches rather than one drop:

- Apply foundation, backend and security changes first, with tests.
- Merge frontend and i18n changes next, keeping custom routes, components and messages.
- Update dependencies, configuration, infrastructure and docs last.

Never run `init.sh` or `init.ps1` again on an initialized app, and never copy the template repository over your working tree.

## Handle Migrations and Compatibility

The template ships no EF migrations; init creates your `Initial` migration in the app. Later template changes to the EF model therefore have no migration to apply for you.

### Migration ordering

1. Keep all migrations already applied to any shared or production database unchanged. Never delete or edit them; add new migrations only.
2. Merge the template's entity, configuration and constraint changes into the app.
3. Restore tools and add one migration for the template delta, separate from your own feature migrations:

   ```bash
   dotnet tool restore
   dotnet ef migrations add AddNetrockV310 \
     --project src/backend/<Name>.Infrastructure \
     --startup-project src/backend/<Name>.WebApi \
     --output-dir Persistence/Migrations
   ```

   Rename the migration to describe the actual delta. If the release adds a specific schema fix, follow its named migration command in [Before You Ship](before-you-ship.md) and [Multitenancy](multitenancy.md) instead of inventing a new name for it.
4. Review the generated migration and its SQL. Confirm it contains only the delta, keeps your custom tables, and does not recreate your `Initial` migration or drop custom columns.
5. Order work according to the release's upgrade notes and the app's data:
   - Review custom tables against [table ownership](tenant-boundaries.md) when the release changes workspace rules, row security, grants or database preparation. Unclassified custom tables can stop preparation or startup.
   - Apply schema migrations before the new code starts, as described in [database preparation](before-you-ship.md#database-preparation). The API verifies its exact migration history at startup.
   - Stop older API processes before migrating. Do not run mixed application versions, and do not run the old application against the upgraded schema.
   - Follow any offline reconciliation or workspace cutover procedure linked from the release. A schema migration alone does not replace those steps.
   - If a new constraint needs existing custom data backfilled, do it in a reviewed, bounded migration or maintenance step before enforcing the constraint. Test it on synthetic rows, including rows that violate the rule.
6. Run database preparation as the schema owner with the restricted runtime login, and keep the owner connection out of the API runtime. For published builds, use the `--prepare-database` preparation command described in [Before You Ship](before-you-ship.md#database-preparation).
7. Rehearse the whole sequence on a disposable database restored or initialized to look like the app's current schema, including your own `Add*` migrations. Confirm old data survives, custom tables stay intact and the new API starts cleanly with the restricted login.

### Compatibility

- Read breaking changes from the release notes first. Check endpoint routes, request and response shapes, error codes, status codes, cookie and token behavior, auth callback URLs, and required configuration.
- Update every consumer of the API in the same branch: SvelteKit, mobile apps, scripts or other backend clients. Deploy the API and its matching clients together as the release requires; template guidance is one API instance and no mixed versions.
- If the release changes session, token or encryption behavior, follow its security notes and plan for users to sign in again or rotate secrets in a coordinated window. Never test with production secrets or production data.
- If the release changes frontend messages, add every new key to every locale your app supports. Keep your custom palette and brand values.

## Update Configuration, Dependencies and Clients

### Configuration and secrets

Compare `appsettings.json`, `appsettings.Development.json`, `.env.example`, Aspire `Program.cs`/`appsettings.json` and `Properties/launchSettings.json` from the clean diff, not by overwriting your files.

- Add new required keys with safe empty or documented placeholders in tracked files, and set real values in your environment or secret store. Never commit template dev passwords, sample JWT/OAuth/assistant keys or seed credentials.
- Preserve your local ports, hosts, CORS origins, connection strings, storage buckets, email addresses and OAuth providers. If template behavior depends on a new option, add it with your app's value and note it in the upgrade notes.
- Review removed or renamed keys and remove stale references in your custom code and deployment manifests.
- Rotate secrets only when the release requires it or a secret was exposed. Keep old keys available during a coordinated rollout where the release says so.

### Dependencies and toolchain

- Merge `src/backend/Directory.Packages.props`, csproj package references, `global.json`, `.config/dotnet-tools.json`, `src/frontend/package.json` and `src/frontend/pnpm-lock.yaml` carefully. Keep app-only packages.
- Do not downgrade the app's required runtimes or bypass the repository's LTS policy. Check the release notes for new .NET, Node, pnpm or Aspire requirements.
- Restore and regenerate the lockfile instead of hand-merging it:

  ```bash
  dotnet tool restore
  dotnet restore src/backend/<Name>.slnx
  cd src/frontend && pnpm install
  ```

- Run the app's full verification after dependency changes; see [Verify Before a PR](development.md#verify-before-a-pr).

### Generated clients and translations

- After merging backend endpoint and DTO changes, regenerate the frontend API types:

  ```bash
  cd src/frontend && pnpm run api:generate
  ```

  Never hand-edit `src/frontend/src/lib/api/v1.d.ts`. Review its diff for contract changes, then update pages or components that use changed fields, statuses or error codes.

- If the app has other generated clients, regenerate them from the updated OpenAPI document with the same tooling used for that client, and update their tests.
- Add new frontend message keys to every locale in `src/frontend/src/messages/`. Keep custom strings out of template message files where possible.

## Rehearse with Synthetic Data

Do not rehearse against a copy of production data or real credentials. Build a disposable database and file store with synthetic accounts, workspaces, custom records and known edge cases. The app's own feature generator is not required; create the custom fixture through your normal seeded test data or API calls.

A rehearsal for a customized app should include:

1. **Baseline run:** start the old build against a database at the old schema with synthetic users, workspaces and custom rows. Run the app tests and save a backup of this disposable state.
2. **Apply the upgrade:** merge the patch on the upgrade branch, resolve conflicts, add the migration and regenerate clients. Stop old processes, apply the new migration, run database preparation and start the new build.
3. **Check both paths:** exercise sign-in, password reset or verification, role or workspace management, your custom endpoint and custom UI, and your own migration's data. Confirm the custom rows and new template columns or tables are both present.
4. **Ordering checks:** repeat on (a) a fresh synthetic database initialized with the new version and (b) the upgraded old database. A fresh install proves migrations and setup still work; the upgraded database proves data compatibility.
5. **Regression checks:** run the repository's verification commands for the stacks that changed:

   ```bash
   dotnet build src/backend/<Name>.slnx -c Release
   dotnet format src/backend/<Name>.slnx --verify-no-changes --no-restore
   dotnet test src/backend/<Name>.slnx -c Release --no-build

   cd src/frontend && pnpm run test && pnpm run format && pnpm run lint && pnpm run check
   ```

   Run `bash src/backend/test-postgres.sh` when the upgrade changes schema, row security, preparation or database-facing code. With the AppHost running, run `cd src/frontend && pnpm run test:e2e` when it touches sign-in, two-factor authentication, role assignment, invitations or the page shell. Add or run tests for the app's custom endpoint and custom migration.
6. **Rollback rehearsal:** restore the disposable pre-upgrade backup and the old build, then verify the old app starts and reads its data. This proves your backup and rollback steps before the maintenance window.
7. **Record results:** note the tested release tags, synthetic fixture, migration name, checks run and any known incompatibility in the app's upgrade PR or session doc.

Use the release's own checks as the floor, not a replacement for app-specific verification.

## Rollback

Prepare rollback before applying the upgrade:

- Keep the pre-upgrade tag, the exact old image digests or build artifacts, and the old configuration and secret version.
- Take a complete pre-upgrade backup of the database and file storage at the old schema. For row-secured databases follow [Before You Ship](before-you-ship.md#backups); a normal owner dump can silently filter rows.
- Record the maintenance window. Do not let new-version writes run during a restore.

If the upgrade fails before any new writes, stop the new version and restore the old build and configuration. If schema migration already ran, the old build requires the matching pre-upgrade database backup; do not assume EF can down-migrate. Restore the backup, restore matching files and secrets, start the old build and verify sign-in plus custom data. If the new version already accepted writes, reconcile or export those records before restoring, or accept their loss explicitly; never restore silently over live writes.

## Worked Example

Synthetic example: `Acme`, initialized from v3.0.0 with single workspace, base port 14000, a custom `Billing` endpoint and table, a UI change on the settings page, a custom `AddBilling` migration, and a local edit in a template file that the target release also changes. Target release: v3.1.0.

1. **Record and confirm the baseline.** `.netrock-provenance.json` says `initialized.release` is `v3.0.0`, commit `<voc0sha>`, options `name=Acme`, `basePort=14000`, `workspaces=single`, `migration=true`, `build=true`. If the file were missing, `git log --grep='chore: initialize'` shows the init commit and `git describe --tags <init-commit>^` maps its parent to `v3.0.0`.

2. **Create the clean comparison.** Clone v3.0.0 and v3.1.0 into `/tmp/netrock-upgrade/base-src` and `target-src`, initialize both with `./init.sh --name Acme --port 14000 --yes --no-aspire`, clean ignored output, remove `.git`, normalize the runtime password, UserSecretsId and volume ID, exclude `Persistence/Migrations/`, then run `git diff --no-index --stat base target` and write `release.patch`.

3. **Apply on a branch.**

   ```bash
   git switch -c upgrade/netrock-v3.1.0
   git apply -p2 --stat /tmp/netrock-upgrade/release.patch
   git apply -p2 --reject /tmp/netrock-upgrade/release.patch
   ```

   Suppose Acme had added a `Company` field to a user response DTO in the same place the release adds `EmailVerified`. The rejected hunk is in `UserResponse.cs.rej`; `git status` shows the file as modified. Open both versions, keep both fields, update the mapper, validator and tests, remove the `.rej` file. Apply the same rule to any rejected frontend hunk: preserve Acme's custom settings block and adopt the upstream fix around it.

4. **Keep custom migrations and add the template delta.** Acme's existing `AddBilling` migration stays untouched. After merging the v3.1.0 model changes, run:

   ```bash
   dotnet tool restore
   dotnet ef migrations add AddNetrockV310 \
     --project src/backend/Acme.Infrastructure \
     --startup-project src/backend/Acme.WebApi \
     --output-dir Persistence/Migrations
   ```

   Review the generated migration and SQL, confirm the `Billing` table and the new v3.1.0 changes are both present, and follow any v3.1.0 upgrade-note steps such as preparation or an offline reconciliation.

5. **Merge configuration, dependencies and clients.** Keep Acme's port 14000, its CORS origin and its email settings. Add any new v3.1.0 config key with an empty value and set it in deployment secrets. Merge package versions, run `dotnet restore` and `pnpm install`, then run `cd src/frontend && pnpm run api:generate` to update `v1.d.ts` for both Acme's `Billing` endpoint and the v3.1.0 user response field. Add any new messages to both English and Czech if both locales are enabled.

6. **Rehearse with synthetic data.** Seed two synthetic users, a workspace, a custom `Billing` row and an account whose data exercises the v3.1.0 change. Run the old build, back up the disposable database, apply `AddNetrockV310`, run preparation as the owner, start the new build and check sign-in, custom billing and the new response field. Run the verification commands plus `bash src/backend/test-postgres.sh` and the e2e smoke test. Restore the backup, start the old build and verify the synthetic billing row is readable.

7. **Ship with notes and rollback ready.** Commit the upgrade with the provenance update (append v3.1.0 to `adopted`), list conflicts resolved, migration name, config keys and checks run. Deploy with a pre-upgrade backup, old image digest and rollback steps written down.

## Release-Notes Checklist for Maintainers

Each template release that changes application code should make adoption predictable. Include these items in GitHub release notes (and link the relevant docs):

- **Release identity:** tag, full commit SHA, and the previous release used as the comparison baseline.
- **Compatibility:** breaking changes, changed endpoints/DTOs/statuses/error codes, auth or token behavior, supported .NET/Node/pnpm/Aspire versions, and whether clients must deploy together.
- **Existing projects:** every schema change, the named EF migration command to generate it, ordering, required data backfill or constraints, and any linked offline procedure (workspace cutover, lock reconciliation, owner transfer).
- **Configuration and secrets:** new, removed or renamed settings and env vars, changed defaults, required secret rotation, and new prerequisites for database preparation or startup.
- **Dependencies and toolchain:** package or framework bumps, lockfile impact, new tools, and any policy hold.
- **Frontend and clients:** regenerated `v1.d.ts` or other clients, new i18n keys/locales, changed routes or permissions, and visual or accessibility fixes.
- **Template-only changes:** init script or docs changes that initialized apps should not copy, and which files are template-only.
- **Validation done:** releases tested against fresh init and, where relevant, a customized fixture with custom endpoints, UI changes and a migration; note known gaps.
- **Rollback notes:** whether the release requires a backup/restore, irreversible data steps, or a coordinated secret/key rollback.
- **Where to get help:** link to this page for the comparison and rehearsal workflow.

## Safe to Automate

Record this before proposing new tooling. This workflow is manual today, and the issue's coordination points fit in as follows:

| Step | Safe to automate | Keep human review |
|---|---|---|
| Read provenance, fetch tags, map baseline commit | Yes: read-only lookup and suggestion | Confirm the inferred baseline when history is missing or rewritten |
| Initialize two clean releases and normalize noise | Yes: disposable fixtures with fixed placeholders | Review normalization rules when init adds new generated values |
| Produce normalized diff and change summary | Yes: `#901` change preview can display this report | Decide which changes apply to customized code |
| Apply patch to a branch and flag rejected hunks | Yes: dry-run apply and conflict report | Resolve every conflict and confirm custom behavior |
| Generate OpenAPI clients and i18n key diff | Yes: deterministic regeneration in the branch | Review contract changes and update custom consumers |
| Generate candidate EF migration and SQL | Partially: generate in a disposable checkout and show SQL | Review schema/data safety, ordering, backfill and locks before applying |
| Run format, unit tests and synthetic fixture checks | Yes: disposable databases and no real data | Interpret failures and add custom tests |
| Configuration/dependency merge | Partially: report added, removed and changed keys/packages | Merge versions, keep app-only settings, never copy secrets |
| Production migration, cutover and rollback | No: require an explicit approved runbook | Approve maintenance window, backup, prepare and restore |

`#901` can reuse the normalized clean diff as the preview input. `#904` can reuse the worked-example shape (renamed app, custom endpoint and UI, custom migration, deliberate conflict) as a fixture. Neither is required for this workflow, and apps that never use the feature generator follow the same steps because it relies only on git, init options, release tags and the app's own tests.
