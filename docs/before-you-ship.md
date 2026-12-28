# Before You Ship

> **Covers:** what to configure and run for the first production deploy. **Read this if:** the app works locally and you are deploying the API and frontend containers.

**TL;DR**
- Production config is environment variables on two containers: the API and the frontend. Set them however your platform supports it (env files, UI, secrets manager).
- Supply the JWT signing key and OAuth encryption key from your deployment secret store. New projects leave both values empty in the base API configuration. The API validates both before database initialization.
- Run [database preparation](#database-preparation) as the schema owner before deployment. The API uses a separate restricted login.
- Bootstrap the Superuser with `Seed__Users__0__*`, then remove those vars. Enroll every operator in two-factor authentication before opening access. Record enrollment, verify sign-in and keep recovery codes offline. Enrollment is optional in the application, so check it after recovery and role changes.
- The API refuses to start with `AllowAllOrigins=true` outside Development.
- Run one API instance: caches and rate limits are per process.
- [Decide how to handle privacy and user data](#privacy-and-user-data) before launch.

The path from a working local setup to a first production deploy, grouped from the checklist below.

```mermaid
flowchart TB
    subgraph setup["Configure"]
        config["Config and secrets<br/>ASPNETCORE_ENVIRONMENT, JWT,<br/>OAuth key, CORS, DB, CAPTCHA"]
        dpkeys["Data Protection keys<br/>(your decision)"]
        email["Email<br/>Email__Enabled=true, Email__Smtp__*<br/>Email__FrontendBaseUrl"]
        storage["File storage<br/>FileStorage__*"]
    end
    deploy["Deploy<br/>migrations applied first,<br/>Seed__Users__0__* seeds the Superuser"]
    verify["Verify<br/>/health/ready<br/>OAuth providers<br/>drop Seed vars"]

    setup --> deploy
    deploy --> verify
```

The numbered order is in [First Deploy](#first-deploy).

## Environment Behaviour

Some behaviour depends on `ASPNETCORE_ENVIRONMENT`:

| Behaviour | Development | Every other environment |
|---|---|---|
| `AllowAllOrigins=true` | Allowed | The API refuses to start |
| Database preparation | Aspire runs the owner process | Run a separate owner process before deployment |
| HSTS | Off (HTTP) | On |
| Hangfire dashboard | On | Off: platform operators use the Jobs page in the admin UI's Platform section or `/api/v1/admin/jobs/*` |
| Email | On (`Email__Enabled=true`); under Aspire it goes to MailPit | Off until you set `Email__Enabled=true` ([Email](#email)) |

## Must Do

| Item | Set | Container | Notes |
|---|---|---|---|
| Environment | `ASPNETCORE_ENVIRONMENT=Production` | API | [Environment Behaviour](#environment-behaviour) |
| Instance count | One API replica, no autoscaling | API | [Running More Than One API Instance](#running-more-than-one-api-instance) |
| Database | `ConnectionStrings__Database` | API | Restricted PostgreSQL login |
| JWT secret | `Authentication__Jwt__Key` | API | 64+ random chars: `openssl rand -base64 64` |
| OAuth encryption key | `Authentication__ExternalProviders__EncryptionKey` | API | 32+ chars, generated separately with `openssl rand -base64 32`. Required even before configuring a provider |
| CORS origins | `Cors__AllowedOrigins__0` (`__1`, ... for more) | API | Your production domain |
| Internal API origin | `API_URL` | Frontend | The API base URL reachable from the frontend container. Use a trusted HTTP(S) base URL without credentials, query or fragment. The server forwards session credentials here. Use HTTPS across trust boundaries. |
| Frontend origin | `ORIGIN=https://your-domain.com` | Frontend | Public origin for SvelteKit URLs and its CSRF check, read at runtime. One hostname per deployment: redirect others (for example `www`) to it, or use `PROTOCOL_HEADER`/`HOST_HEADER` behind a trusted proxy ([Troubleshooting](troubleshooting.md#sveltekit-csrf-errors-in-production-403-cross-site-post-form-submissions-are-forbidden)) |
| Links in emails | `Email__FrontendBaseUrl` | API | Your domain, for verification and reset links |
| Email delivery | `Email__Enabled=true`, `Email__Smtp__*` | API | Off by default outside Development ([Email](#email)) |
| CAPTCHA | `Captcha__SecretKey` (API), `TURNSTILE_SITE_KEY` (frontend) | Both | Replace the Turnstile dev keys; site key read at runtime |
| File storage | `FileStorage__*` | API | [File Storage](#file-storage) |
| Proxy trust | `Hosting__ReverseProxy__Trusted*__0` | API | [Proxy Trust](#proxy-trust) |
| Platform operator | `Seed__Users__0__*` | API | [Bootstrap the Platform Operator](#bootstrap-the-platform-operator) |
| OAuth providers | Admin UI | None | After the first deploy ([OAuth Providers](#oauth-providers)) |
| Help assistant (optional) | `Assistant__*`, then the admin switch | API | Off by default ([Help Assistant](#help-assistant)) |
| Data Protection keys | Your decision | Database | [Data Protection Keys](#data-protection-keys) |
| Privacy and user data | Your decision | Both | [Privacy and User Data](#privacy-and-user-data) |

### Email

Set `Email__Enabled=true` (it is `false` in `appsettings.json`) and configure a real SMTP provider with `Email__Smtp__*`. The full rendered email, links included, is stored as a job payload in the `hangfire` schema until the job expires, so protect database access and backups.

<details>
<summary>How delivery works</summary>

- With `JobScheduling__Enabled=true` (default), emails are Hangfire jobs retried on SMTP failure. Successful jobs expire after 24 hours by default; failed jobs stay until deleted.
- With `Email__Enabled=false`, `NoOpEmailService` discards emails, logging the subject (Information) and body lengths (Debug), never the recipient or body.

</details>

### File Storage

Point the API at any S3-compatible provider (AWS S3, Cloudflare R2, DigitalOcean Spaces, Backblaze B2) with `FileStorage__Endpoint`, `FileStorage__AccessKey`, `FileStorage__SecretKey`, `FileStorage__BucketName`, `FileStorage__Region` (if needed) and `FileStorage__UseSSL=true`. Use the `/manage-file-storage` skill for provider-specific values (such as `Region=auto` on R2) or to remove file storage.

For all deployments, including standalone containers, supply an absolute HTTPS URL without embedded credentials. A hostname alone fails validation. With `FileStorage__UseSSL=true` the API rejects HTTP endpoints at startup. The flag alone cannot upgrade the URL. Local Aspire runs use HTTP with the flag off.

#### Upgrading an Aspire deployment

The published manifest expects external storage. Before switching, preserve the current volume, copy any existing files to the target private bucket and verify avatar reads with the new credentials. Retain the old volume until rollback is no longer needed. Local runs still start RustFS and use the same named volume.

| Manifest input | Where it goes |
|---|---|
| `storage-endpoint`, `storage-bucket` | API storage endpoint and bucket |
| `storage-access-key`, `storage-secret-key` | API credentials supplied through your deployment secret store |
| `api-url` | Frontend server's `API_URL`. Use the trusted HTTP(S) base URL described above. The proxy trims trailing slashes. |

If your provider requires a region, add `FileStorage__Region` to the API service environment in your deployment configuration or in the AppHost publish branch.

Before cutover, [trust the frontend proxy](#proxy-trust) by address or dedicated network. Otherwise clients can share one rate limit because the API sees the proxy address. The manifest leaves [automatic header forwarding](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/proxy-load-balancer#forward-the-scheme-for-linux-and-non-iis-reverse-proxies) off so the API processes forwarded headers only through its configured middleware. Keep `ASPNETCORE_FORWARDEDHEADERS_ENABLED` unset. Confirm the application sees the expected client address and scheme through the deployed proxy.

<details>
<summary>AWS S3 checksums</summary>

`RequestChecksumCalculation` and `ResponseChecksumValidation` are `WHEN_REQUIRED` in `src/backend/MyProject.Infrastructure/Features/FileStorage/Extensions/ServiceCollectionExtensions.cs` for broad compatibility. On AWS S3, switch both to `WHEN_SUPPORTED` for end-to-end integrity checksums. `AWS_*_CHECKSUM_*` env vars do not override them.

</details>

### Proxy Trust

Behind nginx or a load balancer, list trusted proxies so rate limiting sees real client IPs. Both are arrays (`__0`, `__1`, ...):

| Variable | Takes |
|---|---|
| `Hosting__ReverseProxy__TrustedNetworks__0` | CIDR blocks |
| `Hosting__ReverseProxy__TrustedProxies__0` | Single IP addresses |

Browser requests reach the API through the SvelteKit proxy, which sets `X-Forwarded-For` from the address it sees and `X-Forwarded-Proto` from the scheme of its own URL (`ORIGIN` or `PROTOCOL_HEADER`, else `https`), and drops any `X-Forwarded-*` or `Forwarded` header the client sent. Prefer `ORIGIN`; set `PROTOCOL_HEADER` only when every request reaches the frontend through a proxy that overwrites that header, otherwise the client controls the scheme again. Trust the frontend container's network on the API. If a reverse proxy sits in front of the frontend, also set `ADDRESS_HEADER=x-forwarded-for` on the frontend container, and `XFF_DEPTH` to the number of trusted proxy hops when there is more than one (default `1`). adapter-node ignores `XFF_DEPTH` without `ADDRESS_HEADER`. Set `ADDRESS_HEADER` only when every request reaches the frontend through a proxy that appends to `X-Forwarded-For`, and keep the frontend port off the public network: otherwise a client can send its own header and spread requests over made-up addresses to get around per-IP rate limits.

### Data Protection Keys

Reset, verification and invitation links are signed with keys in `auth.DataProtectionKeys` (in the `Initial` migration), so they survive redeploys and work across instances. The keys are stored unencrypted: restrict database read access or encrypt them at rest with a certificate or KMS. See [Security](security.md#data-protection--audit).

<details>
<summary>Project initialized before the table existed</summary>

```bash
dotnet ef migrations add AddDataProtectionKeys --project src/backend/MyProject.Infrastructure --startup-project src/backend/MyProject.WebApi --output-dir Persistence/Migrations
```

Its first deploy starts a new key ring, so earlier links stop working and users request new ones.

</details>

<details>
<summary>Project initialized before the workspace directory was added</summary>

For v2.6.3, use the [combined migration](multitenancy.md#upgrading-an-existing-project). The examples below identify changes for earlier or intermediate snapshots. Generate only the delta your application needs.

Generate and review the additive migration in your initialized application. Apply it before deployment.

```bash
dotnet ef migrations add AddWorkspaceDirectory --project src/backend/MyProject.Infrastructure --startup-project src/backend/MyProject.WebApi --output-dir Persistence/Migrations
```

The migration adds six directory tables for workspaces, memberships, roles, assignments, permissions and pending owner offers. It also adds `auth."WorkspaceInstallation"` for the deployment mode and `audit."WorkspaceAuditEvents"` for append-only workspace receipts. Projects with an earlier directory migration need an additional migration for any missing tables. Fresh installations include them in the initial migration. For intermediate builds, also include the unique offer ID, the restricted assignment-to-role foreign key and the nullable workspace audit target ID. Remove existing assignments before deleting a role. Builds with workspace invitations also need `auth."WorkspaceInvitations"`, with its unique invitation ID, unique workspace and email pair and the composite foreign keys to the issuing membership and the granted role. Owner preparation installs [its row policies](../src/backend/database/workspace-invitation-row-security.sql) after the audit policies.

Intermediate builds also need the transfer constraints on `auth."WorkspaceOwnerOffers"`, including both membership references with cascading deletion and the generated platform and workspace receipt IDs. Include `auth."AssistantWorkspaceUsage"` for workspace request budgets. Builds with operator support grants also need `auth."WorkspaceSupportGrants"`, with its partial unique index on open grants per operator, the fixed 15-minute lifetime check and the restricted foreign keys to the start audit event and the workspace. Create it before the directory policies, which read it. The runtime login needs SELECT and INSERT on that table and UPDATE only on `EndedAt`, `EndedByUserId` and `EndReason`. Revoke any table-wide UPDATE granted by an intermediate build before preparing the database. Run the owner command `--prepare-database` again after migration to install and verify the policies and grants. Keep activation disabled while legacy routes share account and workspace privileges.

Upgrading from v3.2.0 requires an additive migration for `auth."AssistantWorkspaceKeys"` and `auth."AssistantFundingUsage"`. Keep the existing assistant encryption secret. Run owner preparation before starting any API or worker. It installs the [funding row policies](../src/backend/database/assistant-funding-row-security.sql) and grants only SELECT, INSERT and UPDATE. Verify the [runtime login](../src/backend/database/verify-assistant-funding.sql) on a fresh connection. Both tables start empty.

Include `auth."AssistantWorkspacePolicies"`, `auth."WorkspaceConversations"` and `auth."WorkspaceExchanges"` in the same migration. Include the single-column index on `WorkspaceConversations.UpdatedAt` for retention. Use the owner command to install their row policies. The hourly cleanup uses the database clock to delete dormant workspace conversations and their encrypted exchanges, even when chat history is disabled. It cannot read the chats. Verify that a saved chat is private to the original membership and that deleting a membership removes its saved chats.

Owner preparation grants the runtime read-only access to the installation record. An upgrade requires [offline cutover](workspace-cutover.md) before the new runtime will start. Never run earlier binaries on the upgraded schema. Restore the matching offline backup. If policy installation stops partway through preparation, keep the API offline, correct the reported problem and rerun preparation before restarting.

</details>

<details>
<summary>Project initialized before sign-in sessions were recorded</summary>

Generate and review the additive migration in your initialized application. Apply it before deploying the API.

```bash
dotnet ef migrations add AddUserSessions --project src/backend/MyProject.Infrastructure --startup-project src/backend/MyProject.WebApi --output-dir Persistence/Migrations
```

Schedule a maintenance window and tell users they must sign in again. Stop all older API instances before enabling the new version. Apply the migration to create the empty `auth.Sessions` table and its indexes. Never backfill it from existing refresh tokens. Version 2.6.3 already stored some family IDs without recording a sign-in. Those credentials cannot establish an active session.

Verify that an old access token and an old refresh token both return 401. A fresh sign-in should create a session and a refresh token together. Verify that sign-in, refresh and logout all work before restoring traffic. Keep older instances offline because they can still accept unbound credentials.

</details>

<details>
<summary>Project initialized before sessions recorded a verified sign-in</summary>

Generate and review the additive migration in your initialized application. Apply it before deploying the API.

```bash
dotnet ef migrations add AddSessionVerifiedSignIn --project src/backend/MyProject.Infrastructure --startup-project src/backend/MyProject.WebApi --output-dir Persistence/Migrations
```

This adds the nullable `VerifiedSignInAt` column and the `CK_Session_VerifiedSignIn` check constraint to `auth.Sessions`. Existing sessions keep `NULL`, which counts as no proof. Never backfill the column from `CreatedAt`, refresh tokens or audit events. A local password or two-factor sign-in establishes proof for operator recovery. Ordinary session refresh keeps the original value. Apply the migration before any new API instance starts. Older instances write `NULL`. The combined workspace upgrade still requires all old instances to stop before migration and reconciliation.

</details>

<details>
<summary>Project initialized before administrative locks were recorded separately</summary>

Generate and review the additive migration in your initialized application. Apply it before deploying the API.

```bash
dotnet ef migrations add AddAdministrativeLocks --project src/backend/MyProject.Infrastructure --startup-project src/backend/MyProject.WebApi --output-dir Persistence/Migrations
```

This creates `auth.AdministrativeLocks` and `auth.OwnershipRevocations` and adds the nullable approval receipt, `CK_WorkspaceMembership_Approval` check constraint and active owner index to `auth.WorkspaceMemberships`. Authentication checks `auth.AdministrativeLocks` on each request. Apply the migration before starting any new instance. Stop old writers and take a backup first. Do not mix application versions.

**Upgrading a database with legacy locks.** Keep the application offline and follow the [legacy lock reconciliation guide](legacy-lock-reconciliation.md) for every active Identity lockout. That field alone cannot tell an administrative lock from a temporary lockout. Reconcile each administrative incident with a distinct audit receipt and a matching lock row before allowing operator changes. Never guess from the expiry date. If an account is ambiguous or no confirmed, non-invited operator would remain available, keep the application offline until resolved. A fresh installation starts with no locks.

</details>

### Bootstrap the Platform Operator

Set these on the API container to create the first Superuser:

```env
Seed__Users__0__Email=...
Seed__Users__0__Password=...
Seed__Users__0__Role=Superuser
```

Seeding is the only way to create or restore an operator; the API never assigns Superuser. Remove the vars once the operators exist: while set, every startup re-grants the role to a confirmed account with that email (unconfirmed accounts are skipped with a warning), undoing demotions. Create Admins through the UI.

### Authentication keys on upgrade

Check the effective configuration of the running API before upgrading. Projects initialized through v3.0.0 may have both keys in the API's tracked `appsettings.json`. New template defaults do not change an existing checkout or its Git history. Remove tracked values after provisioning replacements. Never deploy with the Development or Testing environment to obtain their sample keys.

- If you already supply private keys externally, keep those values across this upgrade. Configure every runtime instance consistently. The database preparation job needs neither key.
- Treat a JWT signing key that was committed or shared as exposed. Rotate it across all instances during a coordinated rollout, revoke affected sessions and plan for users to sign in again.
- Changing the OAuth encryption key makes previously encrypted provider secrets unreadable. Secure an independent operator sign-in first. Arrange replacement client credentials at the upstream providers, switch the encryption key during maintenance, save fresh credentials for each provider, then verify sign-in before reopening access. Protect backups and any retained old keys separately.
- Published Aspire configurations take `jwt-secret` and `oauth-encryption-key` as secret parameters. Review all other deployment settings, including storage, HTTPS and the frontend API address, before publishing.

### OAuth Providers

Before granting a platform role or workspace ownership, have the account holder review **Settings → Connected Accounts** and remove unneeded links. Require a successful local two-factor sign-in for each of these accounts. Verify enrollment again after recovery, an administrative 2FA reset or a role change. The application does not enforce that deployment policy.

- An account with local 2FA or any platform role must sign in before connecting a new provider. Invited operators need their set-password link first. For other accounts, including workspace owners without those protections, verified email on both sides can create a link.
- Existing links survive promotion and 2FA enrollment. Provider sign-in skips the local second factor. Verify email, MFA and recovery policies at each provider before enabling it. Leave it disabled if you cannot enforce the required assurance.
- Keep a tested local sign-in for peer recovery, opening or revoking diagnostics, provisioning, first-owner nominations and withdrawals, suspension, resumption and ownership transfer offers. These operations require a local sign-in less than 15 minutes old. Test a second operator’s recovery path.

After the first deploy, sign in as the Superuser and configure OAuth providers in the admin UI's Platform section, using a client ID and secret from each provider's developer console. Enable, disable, test and update them without redeploying. Before disabling a provider, the UI says how many users have no other sign-in method; they can still set a password through the reset link.

<details>
<summary>Project initialized before provider updates checked for concurrent changes</summary>

Existing projects need a migration for the EF Core model. The version maps to the PostgreSQL `xmin` system column, so the generated migration lists an `xmin` column but its SQL changes no table:

```bash
dotnet ef migrations add AddProviderConfigVersion --project src/backend/MyProject.Infrastructure --startup-project src/backend/MyProject.WebApi --output-dir Persistence/Migrations
```

</details>

- **Microsoft.** In the Entra app registration, open Token configuration and add the optional claims `email` and `xms_edov` to the ID token. Without them, Microsoft users still sign in to accounts already linked to them, but are never auto-linked to an existing account by email and cannot create a new account (they sign up another way and link Microsoft in Settings). A tenant admin can set a user's mail to any address, so only `xms_edov` proves the email. Auto-link still needs `xms_edov` to be true in each token, and Microsoft may not issue it for personal Microsoft accounts (such as @outlook.com), so those users may never auto-link or sign up with Microsoft even with both claims configured.
- **Facebook** reports no proof that the user owns the email, so it never auto-links by email and never creates an account. Users sign up another way, link Facebook in Settings while signed in, and from then on sign in with it.

### Help Assistant

The assistant, saved conversations and personal provider credentials default to off. Follow [Assistant deployment](assistant.md) for a sample provider catalog, model permissions, secret rotation and the upgrade procedure.

1. Provision a dedicated `Assistant__EncryptionKey` through your API secret manager. Use the same secret and approved provider catalog on every API instance. Existing installations must re-enter credentials previously encrypted using the OAuth configuration.
2. Approve the HTTPS destinations, protocols and model IDs, then set `Assistant__Enabled=true`. The API supports Anthropic Messages and OpenAI Chat Completions. Check premium and restricted model assignments, including any aliases. See [Assistant deployment](assistant.md#grant-and-test-access).
3. Grant `assistant_settings.manage` to platform operators and `assistant.use` to the roles that should have chat access. Set daily limits in **Platform → Assistant**, save the connections and credentials, turn on the switch and test with a limited user. Each test consumes quota. Changing the selected provider preserves other saved connections. Setting `Assistant__Enabled=false` overrides the runtime switch.
4. Decide whether users may save history or supply personal credentials. Each requires a separate deployment setting and permission. Operators can turn personal keys off at runtime; `Assistant__AllowPersonalKeys=false` turns them off for good. Set retention before enabling history and verify deletion. Explain what data goes to the provider, including recent exchanges when continuing a saved conversation, in your privacy notice. See [Security](security.md#ai-help-assistant).

<details>
<summary>Project initialized before the help assistant switch</summary>

Follow the [assistant migration instructions](assistant.md#upgrade-and-rotate-secrets). Projects predating the switch also need `AssistantSettings` and `AssistantUsage`. Preserve any existing switch state and initialize the user and deployment limits to 20 and 500 respectively. Backfill `AssistantUsage.UserId` from each nonzero counter ID that still has an account, remove orphan counters and keep the deployment owner null before applying the cascading foreign key.

Before enabling multiple workspaces, review daily budgets. The default ceiling per workspace changes from the deployment total to half that total rounded up. Existing usage still counts until midnight UTC. A switch during the day can exhaust the new allowance immediately. Set `Assistant__WorkspaceDailyLimit` explicitly to choose a different maximum. Workspaces still share the deployment budget, so a ceiling does not guarantee capacity. In multiple-workspace mode, shared billing for tiered models also requires `Assistant__AllowSharedTieredModels=true`. Keep both settings consistent across replicas.

Projects initialized before 2.6.3 also need the nullable `AssistantSettings.PersonalKeysEnabled` column. Leave existing rows null to keep current personal key behavior.

</details>

## Privacy and User Data

Your team is responsible for the privacy notice, legal basis for processing and retention periods. This technical checklist does not provide legal advice.

- [ ] **Privacy notice.** Add a page such as `src/frontend/src/routes/(public)/privacy/+page.svelte`. Link it from `RegisterForm.svelte` and `LoginForm.svelte` in `src/frontend/src/lib/components/auth/` and from `src/frontend/src/lib/components/layout/UserNav.svelte`. Describe the data below and what you share with providers. For example, Turnstile checks can send the visitor's IP address to Cloudflare.
- [ ] **Consent.** If your product needs registration consent, add a checkbox to `RegisterForm.svelte` and update `RegisterRequest` and `RegisterRequestValidator` in `src/backend/MyProject.WebApi/Features/Authentication/Dtos/Register/`. A required field breaks existing clients.
  - Record what the user agreed to, the text version and the time. The `Register` audit event records account creation only. Registration can succeed even if that event fails to save.
  - Plan separately for OAuth sign-up (`POST /api/auth/external/callback`) and admin invitations (`POST /api/v1/admin/users`). Both bypass `RegisterRequest`.
- [ ] **Data access and export.** Choose a manual process or build an export. `GET /api/users/me`, `GET /api/users/me/audit` (paginated) and `GET /api/users/{userId}/avatar` provide only part of the data. Include records from features you add.
- [ ] **Erasure.** Compare the table below with your retention rules. Settings uses `DeleteAccountDialog.svelte` and `DELETE /api/users/me`. OAuth-only users must first set a password. Admins use `DELETE /api/v1/admin/users/{id}`. Neither path can delete the last platform operator, or a workspace owner before ownership is transferred.

| Data | When the account is deleted |
|---|---|
| Account row in `auth.Users` (name, email, phone, bio, password hash, creation time, pending invitation time) | Deleted |
| Role assignments, linked OAuth logins, 2FA secret, refresh and email tokens in the `auth` schema | Deleted with the account row |
| Workspace memberships and their workspace role assignments | Deleted in the same transaction. Other members and workspaces are unchanged |
| Saved assistant history, including encrypted exchanges | Membership history is deleted with the membership. Account history is deleted with the account. This has no effect on provider copies |
| Personal assistant credentials and usage | Personal keys and account-specific counters are deleted. Workspace and deployment totals remain. Revoke the key at the provider separately |
| Workspace invitations | Deleting the recipient clears the account binding. The entered address can remain after expiry. Schedule [owner cleanup](expired-invitation-cleanup.md) and repeat it after a restore. Reissue replaces the row. Deleting the issuing membership or referenced role can also remove it |
| Workspace and platform receipts | Historical actions can retain identifiers. Apply a separate audit retention policy |
| Avatar in file storage (`avatars/{userId}.webp`) | A failed deletion leaves the file behind. Check the logs and retry cleanup |
| Audit events in `audit.AuditEvents` (user ids, actions, times, metadata) | Kept, and no job removes them. Metadata can include the free-text reason an admin gave for disabling 2FA. The API no longer returns the deleted user's trail, but platform operators still see their events in the audit log (`audit.view`) by user id |
| Email jobs in the `hangfire` schema, sent ones included (address and content) | Kept until the job expires or is deleted ([Email](#email)) |
| Logs (events name users by id) and database or storage backups | Unaffected. Set retention where you store them ([Logging](#logging), [Backups](#backups)) |

Include a step in your restore procedure to reapply deletions made after the backup.

## Build the Images

The project does not prescribe an orchestrator, pipeline or registry. Both images run as non-root.

| Image | Dockerfile | Port |
|---|---|---|
| API | `src/backend/MyProject.WebApi/Dockerfile` | 8080 |
| Frontend | `src/frontend/Dockerfile` | 3000 |

The API image strips `appsettings.Development.json` and `appsettings.Testing.json` and includes a health probe binary.

### Database preparation

Choose the mode before preparing a new database. Check the [project README](../README.md) and AppHost settings. With `DatabasePreparation:InitializeMultipleWorkspaces=true`, Aspire passes the opt-in to the preparation process, including in its published manifest. Outside Aspire, set `DatabasePreparation__InitializeMultipleWorkspaces=true` on that process for the first run. Either mode creates one pending workspace. An existing single-workspace installation requires the [offline transition](enable-multiple-workspaces.md#change-an-existing-installation). A conflicting opt-in stops preparation, possibly after schema migrations have run.

For upgrades from v2.6.3, check which role owns the database and application objects. If they belong to `postgres`, follow the [offline owner transfer guide](owner-transfer.md) first. Rehearse on an isolated restore before the maintenance window. Keep the application offline until the [legacy lock reconciliation](legacy-lock-reconciliation.md) and all remaining upgrade checks are complete.

Give the API and worker processes a dedicated PostgreSQL login. Provision it before deployment with `LOGIN NOINHERIT NOSUPERUSER NOCREATEDB NOCREATEROLE NOREPLICATION NOBYPASSRLS`, a secret from your deployment system and no role memberships. It must own no application objects and have no schema creation privileges. Use a separate non-superuser owner for migrations. It must own the database, application schemas and their tables. Keep the owner connection out of the web and worker environments.

Use a dedicated owner without CREATEDB, CREATEROLE, REPLICATION, BYPASSRLS or membership in other roles. Revoke temporary maintenance grants before preparation. Preparation refuses members of the owner role with one exception for managed clusters. PostgreSQL may [automatically grant administration](https://www.postgresql.org/docs/18/role-attributes.html) to the role creator. Preparation accepts a single bootstrap grant to a trusted CREATEROLE administrator with ADMIN enabled and both SET and INHERIT disabled. Review this administrator as fully trusted because it can grant itself access. Include every principal that can administer it or assume its role. Check indirect grants and SET privileges separately from the transfer report of inherited access. The offline superuser transfer requires removal of even that grant.

Review [each custom EF table](tenant-boundaries.md#adding-a-mapped-table) before migration. Preparation and startup reject unclassified tables.

Preparation rejects third-party grants on mapped tables, job tables, their columns and associated sequences, even for reporting or backups. Remove owner defaults that would share future tables or sequences globally or in these schemas. Review cluster-wide authority separately, including superusers, administrators and membership in `pg_read_all_data` or `pg_write_all_data`. Object grants alone cannot identify all privileged access. Keep those credentials outside the application. Only trusted processes may connect with a role that can access workspace tables because the application sets the session context used by row policies.

Use PostgreSQL 18, the version tested against the stored directory policy expressions. Grant the runtime login `CONNECT` on this database. Review installed extensions and their public objects. Preparation permits the original read-only public grants on extension tables and views, such as those from `pg_stat_statements`. Changes to these grants require inspection before deploying.

Run one preparation job per deployment over a direct connection. Its session-level lock cannot work through a transaction pooler. A concurrent run exits immediately. Retry only after checking the first job's outcome. In published Aspire deployments, supply `owner-database` for preparation and `runtime-database` for the API, both pointing to the same database, and set `runtime-db-role` to the latter login. The development passwords generated by init live in the initialized repository. Never reuse them in production.

1. Review the generated migrations, stop older processes, drain queues and take a backup. Rehearse upgrades in isolation before touching production. No replica may serve during preparation. The API checks its exact migration history at startup only. A downgrade after migration requires restoring the matching backup before starting the previous build.
2. Run `dotnet MyProject.WebApi.dll --prepare-database` from the published API directory with the owner connection in `ConnectionStrings__Database` and the restricted login name in `DatabasePreparation__RuntimeRole`. Substitute your initialized project name. Match the application's `JobScheduling__Enabled` setting. Leave `DatabasePreparation__DevelopmentPassword` unset. Preparation retries transient connection failures before taking the lock. The process has a ten-minute deadline. Set `Command Timeout` in the owner connection for long migrations within that deadline. Schema migrations run with `row_security = off` so PostgreSQL rejects queries that would silently filter rows for the owner. Plan workspace data changes as separate scoped maintenance with explicit row counts.
3. Verify that only the restricted login can serve requests. Migration and scheduler version tables are read-only to this login. The audit log allows reads and inserts. Disabling scheduling leaves any previously installed job storage and its grants intact.
4. On failure, keep traffic off. Inspect the migration history, ownership, job storage and [directory checks](tenant-isolation-tests.md#directory-policies-under-a-restricted-login) before retrying. A later failure can occur after a migration has already committed.
5. For a populated v2.6.3 upgrade, complete [legacy lock reconciliation](legacy-lock-reconciliation.md) and [workspace cutover](workspace-cutover.md) while offline. For a fresh install, preparation creates the pending workspace automatically.
6. Start the API with the restricted connection in `ConnectionStrings__Database`. Startup verifies storage before seeding and serving requests. Follow [first owner setup](multitenancy.md#deployment-status). Repeat preparation when deploying upgrades or enabling job scheduling.

## First Deploy

1. Set the [Must Do](#must-do) variables, including `Seed__Users__0__*`.
2. Run [database preparation](#database-preparation) as a separate task and verify a zero exit code.
3. Deploy the API and frontend containers ([images](#build-the-images)). Startup seeds the Superuser.
4. Check `/health/ready` ([Monitoring](#monitoring)).
5. Sign in as the Superuser and configure [OAuth providers](#oauth-providers).
6. Remove the `Seed__Users__0__*` vars.

## Should Do

### TLS Termination

The containers serve plain HTTP. Terminate TLS in a reverse proxy (nginx, Caddy, Traefik) or your platform, then set up [Proxy Trust](#proxy-trust). `Hosting__ForceHttps` (default `true`) does not enable HTTPS: it makes the API treat every request as HTTPS, for TLS-terminating proxies that connect over plain HTTP.

### Logging

Set `OTEL_EXPORTER_OTLP_ENDPOINT` to your OpenTelemetry collector (Grafana, Datadog, ...). Locally, logs show in the Aspire Dashboard.

Before enabling export, inspect synthetic traces and log events at the collector. The application includes formatted messages and scopes. A request log that omits its query cannot guarantee that spans, proxies or third-party sinks do the same. Disable request and response body capture. Check headers, callbacks, exception details, search text, emailed links, assistant questions and provider replies. Restrict collector access and set a deletion schedule. Treat account and membership IDs as linkable data.

### Rate Limits

Review the `appsettings.json` defaults for your traffic. See [Security](security.md#rate-limits).

### Backups

Automate complete PostgreSQL backups. For an offline change, stop all writers first and keep a separate pre-upgrade copy. Save matching database roles, protected keys, configuration and file storage. Restrict archive access as tightly as production access.

**Forced row security applies to the application owner.** A normal owner dump fails. Never add `--enable-row-security` to get past the error. A filtered dump can restore successfully with entire workspaces missing. Use a provider snapshot that includes all rows, or an isolated database administrator with full read access across row security. Keep those credentials out of the application. Never grant the owner or runtime login `BYPASSRLS`.

For a logical backup, select the source with the backup service's PostgreSQL environment. Restore to a new empty isolated database with the original roles present. Keep ownership and grants intact. Skip neither ACLs nor owners.

```sh
pg_dump -Fc -f before-change.dump
pg_restore --exit-on-error -d "$EMPTY_REHEARSAL_DB" before-change.dump
```

Compare every table's row count and contents under full access, including workspace memberships, audit and encrypted history. Check policies, forced row security and runtime grants. Repeat the relevant offline inventory as the owner and compare its fingerprint with the source. Stop if anything differs. Before serving traffic, repeat [database preparation](#database-preparation) with the matching release, finish the required offline steps and verify startup with the restricted runtime login. Use the original release procedure for a pre-upgrade restore.

### Monitoring

Monitor `/health`, `/health/ready` and `/health/live`. `/health/ready` checks PostgreSQL, plus S3 when `FileStorage__Endpoint` is set.

## Frontend SEO and Metadata

- **SEO meta tags:** the root layout sets default Open Graph and Twitter Card tags from `app_name` and `meta_description`; update them in `src/frontend/src/messages/{locale}/core.json`. Add per-page `og:title` and `og:description` in `<svelte:head>` on key public pages.
- **Open Graph image:** add an `og:image` tag in the root layout with an absolute URL to a 1200x630px image in `static/`.
- **Sitemap:** add public routes in `src/frontend/src/routes/sitemap.xml/+server.ts` (only the root by default).
- **Webmanifest:** update `name` and `short_name` in `src/frontend/static/site.webmanifest`.

## Running More Than One API Instance

Run **one API instance**. Each process keeps its own copy of the following state.

| State | With several instances |
|---|---|
| Current user cache (1 minute) | `GET /api/users/me` can return old profile fields for up to 1 minute, even on one instance if a concurrent read refills the cache before a transaction commits. The response resolves roles and permissions on every read. |
| OAuth provider cache (5 minutes) | Another instance can continue using old credentials or a disabled provider for up to 5 minutes. |
| Rate limits | Each instance counts alone, so N instances allow up to N times every limit, sign-in and registration included. |

Workspace admission and privileged writes read live authority from the primary. Workers read pause state from shared job storage. Neither depends on the local profile cache.

JWT validation reads one security stamp from PostgreSQL per authenticated request. Route these reads to the primary. Drain older API instances during upgrade because they can still accept a cached stamp for up to five minutes.

Data Protection keys do not block scaling: every instance reads the same key ring from the database ([Data Protection Keys](#data-protection-keys)).

Before scaling out, address these limits.

1. Set `Caching__Enabled=false`, which reads profiles and provider configuration from the database on demand, or add cross-instance invalidation. A shared second-level cache alone is not enough: HybridCache does not clear the in-process copy on other instances.
2. Replace the in-memory limiters in `src/backend/MyProject.WebApi/Extensions/RateLimiterExtensions.cs` with ones that share their counters.

Back to the [README](../README.md) / [docs index](../README.md#documentation).
