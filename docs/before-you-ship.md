# Before You Ship

> **Covers:** what to configure and run for the first production deploy. **Read this if:** the app works locally and you are deploying the API and frontend containers.

**TL;DR**
- Production config is environment variables on two containers: the API and the frontend. Set them however your platform supports it (env files, UI, secrets manager).
- Init generated a random JWT key and OAuth encryption key and wrote them into `appsettings.json` (and committed it to git). Replace both with secrets from your secret store.
- Migrations only auto-apply in Development: apply them yourself before the first deploy.
- Bootstrap the Superuser with `Seed__Users__0__*`, then remove those vars.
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
| Database migrations | Applied automatically | Apply them yourself |
| HSTS | Off (HTTP) | On |
| Hangfire dashboard | On | Off: platform operators use the Jobs page in the admin UI's Platform section or `/api/v1/admin/jobs/*` |
| Email | On (`Email__Enabled=true`); under Aspire it goes to MailPit | Off until you set `Email__Enabled=true` ([Email](#email)) |

## Must Do

| Item | Set | Container | Notes |
|---|---|---|---|
| Environment | `ASPNETCORE_ENVIRONMENT=Production` | API | [Environment Behaviour](#environment-behaviour) |
| Instance count | One API replica, no autoscaling | API | [Running More Than One API Instance](#running-more-than-one-api-instance) |
| Database | `ConnectionStrings__Database` | API | Production PostgreSQL |
| JWT secret | `Authentication__Jwt__Key` | API | 64+ random chars: `openssl rand -base64 64` |
| OAuth encryption key | `Authentication__ExternalProviders__EncryptionKey` | API | 32+ chars: `openssl rand -base64 32`. Otherwise OAuth secrets stay under the committed init key |
| CORS origins | `Cors__AllowedOrigins__0` (`__1`, ... for more) | API | Your production domain |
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

### Bootstrap the Platform Operator

Set these on the API container to create the first Superuser:

```env
Seed__Users__0__Email=...
Seed__Users__0__Password=...
Seed__Users__0__Role=Superuser
```

Seeding is the only way to create or restore an operator; the API never assigns Superuser. Remove the vars once the operators exist: while set, every startup re-grants the role to a confirmed account with that email (unconfirmed accounts are skipped with a warning), undoing demotions. Create Admins through the UI.

### OAuth Providers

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

The read-only help assistant is off by default. To offer it:

1. Set `Assistant__Enabled=true`, `Assistant__ApiKey` (a secret, from your provider's console) and `Assistant__Model` on the API. Optional: `Assistant__BaseUrl` (default `https://api.anthropic.com`, HTTPS only), `Assistant__MaxOutputTokens` (default 2048), `Assistant__Effort` (default `low`) and `Assistant__Timeout` (default `00:01:00`, at most two minutes).
   Alternatively, approve named Messages-compatible providers on the API. For example, set `Assistant__Providers__Gateway__BaseUrl=https://gateway.example.com` and `Assistant__Providers__Gateway__Models__0=approved-model`. Add further models with consecutive indexes. The original environment connection appears as `Default` when its model is set. Use the same catalog and encryption key on all API instances.
2. Grant `assistant_settings.manage` only to platform roles (the Superuser has it), and `assistant.use` to the tenant roles whose users should see the help.
3. In Platform > Assistant, save the provider and model, then enter a key if needed. Operator keys use `Authentication__ExternalProviders__EncryptionKey`. Set daily request limits, turn on the switch and test the saved connection. Tests consume quota. Changing providers removes the existing credential. To return to the environment key after a change or revocation, save the `Default` connection and choose **Use environment key**. Rotating the master encryption key requires re-entering operator credentials. The platform switch remains reachable while off. `Assistant__Enabled=false` overrides the switch.

Mention in your privacy notice that questions and the page name go to the model provider. See [Security](security.md#ai-help-assistant) for exactly what is sent.

<details>
<summary>Project initialized before the help assistant switch</summary>

Existing projects need a migration for `AssistantSettings` and `AssistantUsage`. If you already have the switch, add the new configuration columns and counters. Preserve the existing switch and initialize the user and deployment limits to 20 and 500 respectively. If upgrading an earlier provider preview, re-enter stored keys for the new encryption purpose. Backfill `AssistantUsage.UserId` from each nonzero counter ID that still has an account, remove orphan counters and keep the deployment owner null before applying the cascading foreign key.

```bash
dotnet ef migrations add AddAssistantSettings --project src/backend/MyProject.Infrastructure --startup-project src/backend/MyProject.WebApi --output-dir Persistence/Migrations
```

</details>

## Privacy and User Data

Your team is responsible for the privacy notice, legal basis for processing and retention periods. This technical checklist does not provide legal advice.

- [ ] **Privacy notice.** Add a page such as `src/frontend/src/routes/(public)/privacy/+page.svelte`. Link it from `RegisterForm.svelte` and `LoginForm.svelte` in `src/frontend/src/lib/components/auth/` and from `src/frontend/src/lib/components/layout/UserNav.svelte`. Describe the data below and what you share with providers. For example, Turnstile checks can send the visitor's IP address to Cloudflare.
- [ ] **Consent.** If your product needs registration consent, add a checkbox to `RegisterForm.svelte` and update `RegisterRequest` and `RegisterRequestValidator` in `src/backend/MyProject.WebApi/Features/Authentication/Dtos/Register/`. A required field breaks existing clients.
  - Record what the user agreed to, the text version and the time. The `Register` audit event records account creation only. Registration can succeed even if that event fails to save.
  - Plan separately for OAuth sign-up (`POST /api/auth/external/callback`) and admin invitations (`POST /api/v1/admin/users`). Both bypass `RegisterRequest`.
- [ ] **Data access and export.** Choose a manual process or build an export. `GET /api/users/me`, `GET /api/users/me/audit` (paginated) and `GET /api/users/{userId}/avatar` provide only part of the data. Include records from features you add.
- [ ] **Erasure.** Compare the table below with your retention rules. Settings uses `DeleteAccountDialog.svelte` and `DELETE /api/users/me`. OAuth-only users must first set a password. Admins use `DELETE /api/v1/admin/users/{id}`. Neither path can delete the last platform operator.

| Data | When the account is deleted |
|---|---|
| Account row in `auth.Users` (name, email, phone, bio, password hash, creation time, pending invitation time) | Deleted |
| Role assignments, linked OAuth logins, 2FA secret, refresh and email tokens in the `auth` schema | Deleted with the account row |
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

## First Deploy

1. Set the [Must Do](#must-do) variables, including `Seed__Users__0__*`.
2. Apply the migrations to the production database (they only auto-apply in Development).
3. Deploy the API and frontend containers ([images](#build-the-images)). Startup seeds the Superuser.
4. Check `/health/ready` ([Monitoring](#monitoring)).
5. Sign in as the Superuser and configure [OAuth providers](#oauth-providers).
6. Remove the `Seed__Users__0__*` vars.

## Should Do

### TLS Termination

The containers serve plain HTTP. Terminate TLS in a reverse proxy (nginx, Caddy, Traefik) or your platform, then set up [Proxy Trust](#proxy-trust). `Hosting__ForceHttps` (default `true`) does not enable HTTPS: it makes the API treat every request as HTTPS, for TLS-terminating proxies that connect over plain HTTP.

### Logging

Set `OTEL_EXPORTER_OTLP_ENDPOINT` to your OpenTelemetry collector (Grafana, Datadog, ...). Locally, logs show in the Aspire Dashboard.

### Rate Limits

Review the `appsettings.json` defaults for your traffic. See [Security](security.md#rate-limits).

### Backups

Automate PostgreSQL backups.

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
| Security stamp cache (5 minutes) | Only the instance that makes a change evicts its entry. Another can keep accepting a revoked access token, or reject a new one issued after a password or role change, for up to 5 minutes. |
| Current user cache (1 minute) | `GET /api/users/me` can return an old profile, roles and permissions. |
| OAuth provider cache (5 minutes) | Another instance can continue using old credentials or a disabled provider for up to 5 minutes. |
| Rate limits | Each instance counts alone, so N instances allow up to N times every limit, sign-in and registration included. |
| Paused job display | The Jobs page can show an outdated paused state and schedule until that job is changed on the same instance or it restarts. The schedule itself is shared. |

Data Protection keys do not block scaling: every instance reads the same key ring from the database ([Data Protection Keys](#data-protection-keys)).

Before scaling out, address these limits.

1. Set `Caching__Enabled=false`, which reads this data from the database each time (at least one extra query per authenticated request), or add cross-instance invalidation. A shared second-level cache alone is not enough: HybridCache does not clear the in-process copy on other instances.
2. Replace the in-memory limiters in `src/backend/MyProject.WebApi/Extensions/RateLimiterExtensions.cs` with ones that share their counters.
3. Read paused jobs from shared storage or synchronize the local paused-job display across instances.

Back to the [README](../README.md) / [docs index](../README.md#documentation).
