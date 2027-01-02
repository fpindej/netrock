# Security

> **Covers:** what this codebase protects, how it does it, and what you still own. **Read this if:** you adopt this codebase, review its security, call its API, or change auth or role code.

**TL;DR**
- Browser sessions use HttpOnly cookies with rotating refresh tokens and reuse detection.
- Two-factor authentication (TOTP) is optional; 10 OAuth providers keep their credentials encrypted in the database.
- Authorization combines permissions with role levels and is enforced only on the server. The frontend mirrors it for display.
- PII is masked on the server unless the caller holds `platform.users.view_pii`.
- Some decisions are yours: Data Protection keys are unencrypted at rest and caches and rate limits are per process. See [What You Still Own](#what-you-still-own).

## What You Still Own

| Topic | Application behavior |
|---|---|
| Data Protection keys | Stores them **unencrypted** in `auth.DataProtectionKeys`. Encrypt them or restrict database read access: see [Data Protection key ring](#data-protection-key-ring). |
| More than one API instance | Run one API instance. Additional instances multiply rate limits and can serve stale profile and OAuth settings. Drain old API instances during upgrades. See [Before You Ship](before-you-ship.md#running-more-than-one-api-instance). |
| Queued emails | When email and job scheduling are both enabled, rendered emails (reset links included) are stored as Hangfire job payloads in the database until the jobs expire: see [Before You Ship](before-you-ship.md#email). |

See the [verification matrix and deployment gates](security-assurance.md) and [full production checklist](before-you-ship.md).

## Sign-in and Sessions

A session is a short-lived access token plus a refresh token that rotates on every use.

`GET /api/users/me/sessions` returns the caller's uncached `activeCount`. A session counts once when it is unrevoked and has at least one unused, unrevoked refresh token matching its ID, account, persistence and absolute expiry. The deadline must reach the next whole UTC second. Concurrent tabs may hold different refresh tokens for the same session. Clearing cookies locally cannot revoke a server-side session.

Each sign-in writes an `auth.Sessions` row and its first refresh token together. A retry after a lost commit response must match the stored account, session ID, token ID, token hash and verified sign-in time before returning credentials.

`VerifiedSignInAt` records when the sign-in that created the session verified the user's own credentials interactively. It is set only by a successful local password check without two-factor authentication, or by the authenticator or recovery code check that completes a two-factor sign-in. The time is taken on the server when that check succeeds. It is capped at the session's creation time and floored to microseconds. External sign-ins, sessions created before the column existed, and every refresh or parallel-tab sibling leave the proof unchanged, so it is `NULL` or keeps the original sign-in's value. Client input and JWT claims never set it. Refresh preserves the session ID (`sid`) and changes the token ID (`jti`). Refresh checks the binding again after a lost claim race. The hourly cleanup removes session rows more than one hour past absolute expiry, including revoked sessions.

Bearer and cookie authentication require one account identifier, one current security stamp and one nonzero `sid` in lowercase hyphenated UUID form. The server reads the account stamp and bound session together on every request. Missing, revoked, expired or mismatched sessions fail authentication. Keep the stamp claim name distinct from `sid`, `ClaimTypes.Sid`, `sub`, `nameid` and `ClaimTypes.NameIdentifier`. A session grants no workspace access on its own.

**Upgrade requires fresh sign-in.** Older refresh families with no matching session record are rejected, even if they already have a session ID. Never synthesize a record from old tokens. Follow the [deployment checklist](before-you-ship.md) before starting the API.

Account-wide revocation records the first `RevokedAt` timestamp on all sessions. This includes logout, password changes and resets, refresh token theft, administrative 2FA disable and administrative lock. Self-service 2FA disable rotates the stamp but retains refresh tokens and session records. Automatic lockouts after failed attempts prevent new sign-ins and leave existing sessions intact.

### Home data and schema upgrade

`GET /api/v1/admin/users` still requires `platform.users.view` and masks other accounts without `platform.users.view_pii`. The usual rank checks apply to mutations. With `sort=Newest`, users with a known UTC `createdAt` appear first, newest to oldest, with ID breaking ties. Home reads four rows and omits undated accounts. The default order is unchanged.

With `pendingInvitationsOnly=true`, the filtered `totalCount` counts accounts created by an administrator still waiting for a first password or verified external sign-in. A successful password reset or external link clears the marker permanently. Expired or undelivered links and temporary lockouts leave the invitation pending. Another password reset link can activate the account. Account deletion removes the marker. Self-registration and external registration never set it.

**Existing projects** need an EF migration before deploying the API. Deploy the API before the frontend because older APIs ignore the filter and report all users as pending invitations. Pass `cancellationToken` by name when calling `IAdminService.GetUsersAsync` because the new optional arguments precede it. On busy installations, build the indexes with `CREATE INDEX CONCURRENTLY` using `migrationBuilder.Sql(..., suppressTransaction: true)` to avoid blocking sign-ins. Fresh databases use the model directly. The template ships no migration. Add these nullable columns without defaults or backfills. Historical creation and invitation state cannot be inferred reliably.

| Table | Columns | Indexes |
|---|---|---|
| `auth.Users` | `CreatedAt`, `InvitedAt` (timestamp with time zone) | `(CreatedAt, Id)` and `(InvitedAt) WHERE "InvitedAt" IS NOT NULL` |
| `auth.RefreshTokens` | `SessionId` (uuid) | `(UserId, ExpiredAt) WHERE "Used" = FALSE AND "Invalidated" = FALSE` |

### Session flow

Sign-in, request validation and refresh token rotation, including what happens when a used refresh token comes back.

```mermaid
sequenceDiagram
    participant B as Browser
    participant P as SvelteKit proxy
    participant A as API
    participant D as PostgreSQL

    B->>P: POST /api/auth/login
    P->>A: forward
    A->>D: store session and hashed refresh token together
    A-->>P: access + refresh cookies
    P-->>B: forward response

    B->>P: any API call
    P->>A: forward cookies
    A->>D: read current stamp and session by account and session ID
    Note over A: invalid session or stale stamp returns 401

    B->>P: POST /api/auth/refresh
    P->>A: forward refresh cookie
    A->>D: verify token binding to unrevoked session
    alt not used yet
        A->>D: mark used + insert successor (one save)
        A-->>P: new cookies
    else reused within grace, under cap
        A->>D: insert sibling token
        A-->>P: new cookies
    else reused outside grace or over cap
        A->>D: revoke all sessions, rotate stamp
        A-->>P: 401, cookies deleted
    end
    P-->>B: forward response
```

- **Token delivery.** The web proxy requests `useCookies=true` on sign-in, two-factor and recovery completion, external sign-in and refresh. The API returns credentials only in HttpOnly cookies for that mode. The normal response keeps empty token strings and the external callback uses nullable token fields. A two-factor challenge still returns its challenge token.
- **API clients.** To receive bearer credentials in JSON, call the API directly with cookie mode off and provide the refresh token in the request body on renewal. When the API reads a refresh token from a cookie, it always renews through cookies, even if the caller omits the flag. Clients that previously copied tokens out of cookie-mode responses must select one channel before upgrading.
- **Cookies** are HttpOnly, Secure and `SameSite=None`, so production requires HTTPS.
- **Lifetime.** By default, “Remember me” keeps the refresh token for seven days. Other sessions last 24 hours and their cookies clear when the browser closes. Refreshing never extends this deadline. The access token and its persistent cookie expire at the earlier of the session deadline and the configured access token expiry, rounded down to a whole second. Validation allows no clock skew.
- **Final second.** If the rounded expiry would be at or before issuance, an otherwise valid refresh returns `auth_token_expired`. This includes a concurrent request eligible for a sibling token. The reuse rules below still apply outside the grace period or above the sibling limit.
- **Reuse grace period.** `Authentication:Jwt:RefreshToken:ReuseGracePeriod` (default 30 seconds, 0 to 2 minutes, `0` disables) absorbs concurrent refreshes from several tabs or SSR, with at most 5 sibling tokens per used token. The server records when the request presents the token, before database work. Retries keep that time for the grace check. Issuance still checks the current time against the family deadline and uses the latest sibling count. Every successor and sibling has its own window and cap. Reuse outside that window or past the cap, logout, password change or reset, admin lock and admin 2FA disable revoke every session, close open two-factor challenges and rotate the security stamp.
- **Administrative lock.** The server checks rank and `platform.users.manage` on each attempt and again after revoking sessions. Lockout, stamp rotation, token and challenge invalidation, and the audit event commit together. A failed audit write rolls back the lock. A retry verifies its audit ID after acquiring the account lock so an intervening unlock is preserved. Cache eviction and the notification email follow commit.
- **Sign-ins in progress.** A sign-in that overlaps a password change or reset, or an account lock, cannot outlive it. If the account was locked or its security stamp changed after the sign-in read the user, nothing is issued and the attempt is audited. The client gets the usual answer for a sign-in that must start again (`auth_login_invalid_credentials`, `two_factor_challenge_not_found` or `external_auth_state_expired`). Anything else that rotates the stamp (a role or permission change, a change to two-factor or sign-in methods) can in rare cases reject a valid sign-in, and the user has to start again.
- **Role and permission changes** rotate the security stamp but keep refresh tokens, so the client refreshes silently into the new permissions. The same goes for starting two-factor setup, turning two-factor authentication on or off, unlinking a provider and setting a first password: access tokens issued before stop working at once.
- **Lockout.** 5 wrong passwords or two-factor codes, counted together, lock a password account for 5 minutes. Completing a password sign-in clears the count; for an account with two-factor authentication, that takes the code too. Parallel wrong passwords are each audited, and each counted until the account locks. Requests already in progress when the lock begins may still have their password or code checked, but no longer sign in. The attempt that trips the lock emails the owner once ("account temporarily locked", with a reset-password link); later attempts send nothing, so the email cannot be used to spam the owner. An admin lock emails the owner at the moment it is applied.
- **No account-existence signal on login.** A locked account, an unknown email and a passwordless account all get the same 401 `auth_login_invalid_credentials` as a wrong password. While locked, the real password is never checked (a correct guess learns nothing), a dummy hash keeps the timing of a wrong password, the failed count does not grow, and no 2FA challenge is issued. Lockout never blocks refresh. One caveat: the attempt that trips the lockout and a password reset request for an existing account send an email, so with email enabled but job scheduling off (SMTP sent inline) those responses wait for the mail server and can be measurably slower. Keep job scheduling on in production so the email is queued.
- **Registration and forgot-password** answer the same whether or not the account exists, and take at least 500 ms so the time does not tell either. Registering a taken email returns 201 with an ID that belongs to nobody, changes nothing and emails the owner. Phone numbers are not verified and not unique, so neither registration nor a profile update tells whether one is used; do not use them to identify an account. The limits: someone who registers an email and then signs in with the password they chose learns whether it was free, because sign-in does not require a verified email. With email enabled but job scheduling off, the inline SMTP send can take longer than 500 ms. The emails to the owner are limited only by CAPTCHA and the rate limit per IP, not per recipient.
- **Logout** needs a valid access token or, when it expired, the refresh token from the cookie or the request body. Either ends every session of the user. Without both it answers 401 `auth_not_authenticated` and still clears the cookies.

Details: [Security stamp validation](#security-stamp-validation) and [Refresh token concurrency](#refresh-token-concurrency).

## Two-Factor Authentication

Two-factor authentication adds a TOTP code (RFC 6238, any authenticator app) after the password.

Two-factor login: the password step returns a short-lived challenge, and a TOTP or recovery code redeems it for tokens.

```mermaid
sequenceDiagram
    participant C as Client
    participant A as API
    participant I as ASP.NET Identity
    participant DB as Database
    C->>A: POST /api/auth/login<br/>(password, rememberMe)
    A->>I: check password
    Note over A,I: repeated failed passwords or codes<br/>lock the account
    I-->>A: password ok, 2FA enabled
    A->>DB: save TwoFactorChallenge<br/>(SHA-256 hash, short-lived, rememberMe)
    A-->>C: RequiresTwoFactor + ChallengeToken
    C->>A: POST /api/auth/two-factor/login (TOTP)<br/>or /login/recovery (recovery code)
    A->>DB: find challenge by token hash
    alt unknown, used, expired or revoked
        A-->>C: 401 two_factor_challenge_not_found
    else too many failed attempts
        A-->>C: 401 two_factor_challenge_locked
    else challenge valid
        A->>DB: FailedAttempts + 1
        A->>I: check lockout, then verify TOTP<br/>or redeem recovery code
        alt wrong code, or account locked (code not checked)
            A-->>C: 401 two_factor_invalid_code<br/>or two_factor_recovery_code_invalid
        else code ok
            A->>DB: mark challenge used,<br/>FailedAttempts - 1
            A-->>C: access + refresh tokens<br/>(persistence from rememberMe)
        end
    end
```

- The challenge is single-use and short-lived. Wrong codes count against it, and after too many it locks (`two_factor_challenge_locked`). They also count towards the [account lockout](#sign-in-and-sessions), so signing in again does not give more guesses. The answer to the code that trips the lockout is the same as for any wrong code. The trade-off is that someone who knows the password can keep the owner locked out; the lock email tells the owner to reset it. An attempt is counted before its code is checked, so parallel requests cannot check more codes than the limit, and only one of them can use the challenge. Revoking the user's sessions (a password change or reset, an admin lock, logout) closes it. An unknown, used, expired or closed challenge returns `two_factor_challenge_not_found`.
- Lockout is checked again when a challenge is redeemed. If failed attempts locked the account after the password step (an admin lock closes the challenge instead), any code gets the wrong-code answer and counts as a failed attempt. The code is never checked, so no recovery code is used up.
- TOTP codes go to `/api/auth/two-factor/login`, recovery codes to `/api/auth/two-factor/login/recovery`.
- Setup generates 10 single-use recovery codes.
- Administration requires `platform.users.manage_2fa` to disable another account’s second factor. The caller must outrank that account. The change revokes its sessions and sends an email notification.
- For an account with 2FA or any platform role, sign in before [linking an external provider](#oauth-flow). Later sign-ins through that link rely on the provider’s authentication policy and skip the application’s local second factor.
- Peer recovery, opening or revoking diagnostics, provisioning, issuing or withdrawing a first-owner offer, suspension, resumption and offering ownership to a member require a local sign-in less than 15 minutes old. A password alone qualifies when two-factor authentication is off. A grant holder can still exit diagnostics, and an owner can withdraw their own transfer offer, from an older valid session.

## External Login (OAuth)

The app runs the OAuth 2.0 authorization code flow itself over `HttpClient`, not through ASP.NET authentication middleware. Provider credentials are encrypted in the database and editable in the admin UI without a redeploy. Flow and linking rules: [OAuth flow](#oauth-flow).

Each provider configuration has an opaque `version`. An update that sends it back as `expectedVersion` fails with `external_auth_provider_config_conflict` if another admin created or changed the configuration since, and nothing is written or audited. The admin UI always sends it, then shows the current configuration for review. An update without it is unconditional.

## Authorization

Global administrative endpoints declare `[RequirePermission]` with a platform permission such as `platform.users.view` or `platform.roles.manage`. Workspace endpoints use membership admission and local owner or permission checks. See [request scopes](multitenancy.md#request-scopes).

- **One check.** `PermissionEvaluator` (Application layer) alone decides whether held permissions cover a required one; the policy handler, `IUserContext.HasPermission`, the escalation guard, the user assignment rule and role management delegate to it.
- **The server decides.** The frontend uses the same claims for route guards, navigation and conditional rendering only.

### Admin Actions on Users and Roles

The main authority checks for an admin change to a user or role, and the error each failure returns. Self-action and system role guards run first; the platform operator lockout guard runs after these checks. Neither is shown.

```mermaid
flowchart TD
    A["Admin change to an existing user or role<br/>(not a description-only edit of a role you hold)"] --> P(["Caller holds the endpoint permission?"])
    P -- no --> D1["403 ProblemDetails"]
    P -- yes --> L(["Caller's level strictly above the target user's or role's?"])
    L -- no --> D2["400 admin_hierarchy_insufficient<br/>or roles_rank_insufficient"]
    L -- "yes, assigning a role" --> R(["Role below the caller's level?"])
    L -- "yes, managing a role" --> E(["Caller holds every permission the role grants?"])
    R -- no --> D3["400 admin_role_assign_above_rank"]
    R -- yes --> E
    E -- no --> D4["403 admin_role_assign_escalation<br/>or roles_target_permissions_unheld"]
    E -- "yes, assigning" --> V(["Role is ranked and the user's email is unverified?"])
    V -- yes --> D5["400 admin_email_verification_required"]
    V -- no --> OK["Allowed (other checks apply)"]
    E -- "yes, managing a role" --> OK
    L -- "yes, other user actions" --> OK
```

- Assigning a role also requires that the role is below your level, that you hold every permission it grants, and, for a ranked role, that the user's email is verified.
- A description-only edit of a role you hold still needs `platform.roles.manage` but skips the level and permission checks; renames and rank changes never do.
- Registration gives a new account no platform role. In one-workspace mode it gets an ordinary membership with no assigned workspace roles.
- You cannot lock or delete yourself, or remove your own roles.
- No operation may leave the system without an eligible top-level platform operator.
- Administrative account creation, email verification, password reset and disabling two-factor authentication recheck current platform authority after database waits and on every attempt. Verification and disabling two-factor authentication commit their audit events atomically. Disabling two-factor authentication also revokes sessions in the same commit.
- Account invitation delivery follows account creation. If token creation or delivery fails, the pending account can already exist. Check the user directory before retrying and send a password reset if needed. Workspace invitations stay inside the app.

Full rules and codes: [Role management rules](#role-management-rules), [User role-assignment read model](#user-role-assignment-read-model) and [Authorization error codes](#authorization-error-codes).

### Role Levels

Roles are ordered in levels. To manage a user or a role, your level must be strictly above theirs.

Platform rank controls global account and role administration. Workspace ownership and local roles are independent.

```mermaid
flowchart TB
    SU["Superuser · 300"] --> CU["Ranked custom platform roles · 1–299"]
    CU --> LOW["Rank 0 · new custom role or no assigned role"]
    SU --> LOW
```

Nobody outranks the Superuser, so the API never assigns it: operators come from `Seed:Users`.

The highest assigned platform rank determines a user’s platform rank. Historical tenant ranks on `Admin` and `User` never count toward that rank.

## PII Compliance

- **Server-side masking.** Email and phone are visible only with `platform.users.view_pii`; everyone else gets masked values (`j***@g***.com`, `***`). Users always see their own data.
- **Workspace members.** The member roster always masks confirmed addresses and hides unconfirmed ones. Platform grants never change that projection. Pending invitations show the address an owner entered. Verify the membership ID before changing access.
- **No PII oracles.** Without `platform.users.view_pii`, admin user search matches only first and last name and orders by last name, first name and id, so neither count nor order reveals whether an email has an account (`AdminUserQueryExtensions`).
- **Free-text audit reasons.** The reason an admin types when disabling someone's two-factor authentication can contain personal data, so the user audit trail returns that event without `metadata` unless the caller holds `platform.users.view_pii` or reads their own trail. The audit log across all users applies the same rule with no own-event exception.
- **Logs.** The request-completion log omits the query string (it can carry PII such as an admin search term), and log events name the acting user by id only. See [Actors in logs](#actors-in-logs).
- **Metrics.** Metric tags take values only from closed sets fixed in code: never a user id, email, IP address or token id. See [Metrics](#metrics).
- **Tokens.** The access token carries the user's email claim.

## Transport, CORS and CSRF

- **Security headers** on every API response: `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy`, `Permissions-Policy`. HSTS outside Development.
- **Caching:** every response under `/api` is `Cache-Control: no-store` unless the endpoint sets its own `Cache-Control`.
- **CSP:** SvelteKit sets a nonce-mode CSP with `script-src` locked down and Cloudflare Turnstile allowed.
- **API proxy.** Configure the trusted API base directly. The proxy encodes route segments separately from query parameters, rejects ambiguous path separators and dot segments, and refuses upstream redirects. A deployment that redirects HTTP to HTTPS must configure the HTTPS endpoint directly. OAuth uses an authorization URL in a JSON response and a separate browser navigation.
- **CORS startup guard:** the API refuses to start with `AllowAllOrigins` outside Development.
- **CSRF:** three layers check `Origin` on `POST`, `PUT`, `PATCH` and `DELETE`. First, in production builds (not under `vite dev`), SvelteKit's built-in CSRF check rejects form-encoded, multipart, `text/plain` and bodiless requests whose `Origin` is missing or differs from the app's own origin (`ALLOWED_ORIGINS` does not relax it). Then the SvelteKit `/api` proxy validates `Origin` against the app's own origin plus `ALLOWED_ORIGINS`. The API's `OriginValidationMiddleware` validates it on requests sent directly to the API (the proxy does not forward `Origin`). On the proxy's JSON path and at the API middleware, requests without an `Origin` header are allowed.

## AI Help Assistant

The [assistant deployment guide](assistant.md) covers setup, provider selection, migration and key rotation. The server checks the following conditions on each question sent to `POST /api/v1/t/{tenantId}/assistant/help`.

1. **Environment.** Enabling `Assistant__Enabled` requires a dedicated `Assistant__EncryptionKey` at startup. The provider and model must be approved and the selected credential must be usable. The administrative switch cannot override an environment disable.
2. **Runtime switch.** A platform operator with `assistant_settings.manage` turned it on (`PUT /api/v1/admin/assistant`, `AdminMutations` rate limit, audited in both directions). It is stored in the single-row `AssistantSettings` table; a missing row, or a row that cannot be read, means off. Every request reads it fresh, so turning it off takes effect on the next request on every instance. The watcher and stream share a switch check every two seconds. Delivery waits for a fresh check when the previous confirmation expires. The API checks again before finalizing the answer. An off or unreadable switch cancels the provider request and returns `assistant_not_available`.
3. **Permission.** The current membership must hold `assistant.use`. An approved workspace owner receives it automatically. Other members need an explicit local role grant. A workspace policy can narrow deployment settings. Without an override the workspace inherits the deployment defaults.
4. **Workspace and session.** The route, current account and `expectedMembershipId` must match live admission. The server checks again at reservation, during streaming and before finalizing. Rejoining creates a distinct membership. No platform permission authorizes a workspace chat.

A caller without `assistant.use` receives `403`. The server filters model choices by the caller's grants and checks the requested model again before reserving quota. Each exact ID listed in `PremiumModels` requires `assistant.premium`, and each ID in `RestrictedModels` requires `assistant.restricted`. A model in both lists requires both permissions. An unavailable or disallowed model returns `404 assistant_not_available` without charging quota or contacting the provider.

- **Session.** Closing the panel preserves the current session in the authenticated layout. Signing out, changing accounts, losing access or detecting an unavailable assistant clears in-memory state and cancels pending work. Saved conversations persist separately.
- **Data sent.** Ordinary help requests include fixed product instructions, the typed question (up to 1,000 characters), the locale and an optional page label. The assistant does not scrape the page or send its URL. Continuing a saved conversation adds up to six previous exchanges, bounded to 12,000 characters. Text entered by the user may itself contain sensitive information.
- **History.** Saving requires `Assistant__History__Enabled=true` and workspace approval with `assistant.history`. The server checks ownership, retention and scope. Conversation titles and completed exchanges are encrypted. Ownership, timestamps and turn counts remain visible to the database. A saved conversation binds its context to the selected provider, destination, protocol, model and credential type. The default retention period is 30 days. Local deletion does not change the provider's retention policy.
- **Destinations.** The server builds an exact allow-list from the configured default and `Assistant__Providers`. Clients choose a provider name and model. The API selects the approved URL and protocol. Anthropic Messages and OpenAI Chat Completions require HTTPS except in loopback development. Redirects, cookies, automatic retries and fallback to another destination or key are disabled. The API rejects enabled Anthropic configurations when the process sets `ANTHROPIC_CUSTOM_HEADERS`, which would add headers to every Anthropic request.
- **Credentials.** A new provider key travels in an HTTPS request body. The API binds the encrypted credential to a provider, destination and protocol. Switching providers preserves existing credentials. Revoking a stored default key suppresses fallback until an operator explicitly selects **Use environment key**. Revoke at the provider to invalidate a key elsewhere. Keep request bodies and headers out of logs.
- **Personal keys.** Using a personal credential requires server policy to allow personal keys, workspace approval, the operator's runtime personal key switch to be on, `assistant.personal_keys`, chat access and the relevant model grants. `Assistant__AllowPersonalKeys=false` is a hard off that no runtime setting overrides. When it is unset, operators can turn keys on only if `Assistant__AllowPersonalKeyOptIn=true` is set explicitly, which only the development settings do. Turning keys off stops in-flight answers, marks listed keys unusable, blocks saving, testing and use, and keeps stored keys. Owners can still list and remove their own keys through the account-scoped `GET /api/v1/assistant/personal-keys` and `DELETE /api/v1/assistant/personal-keys/{revision}`, which need only a signed-in session, no permission or workspace membership, reject workspace selectors and never return a secret. The global switch, tenant scope and model grants apply unchanged. The server verifies the owner, provider and selected key revision. A stale or revoked personal key never substitutes a deployment credential. The same quota checks apply to both.
- **Protection at rest.** AES-256-GCM protects operator keys, personal keys and saved conversations with distinct HKDF purposes derived from `Assistant__EncryptionKey`. OAuth settings are independent. Changing the deployment secret makes previously stored values unreadable without migration. See [Upgrade and rotate secrets](assistant.md#upgrade-and-rotate-secrets).
- **Administration.** `PUT /api/v1/admin/assistant/configuration` accepts the revision from the settings read and rejects stale edits with `409 assistant_configuration_conflict`. Switch, connection and personal key switch changes, in either direction, invalidate in-flight answers. Limits alone apply to future reservations. Status checks always read the switch and cache only the credential validity for that connection revision for up to one minute. `POST /api/v1/admin/assistant/test` sends a fixed help question and discards the reply. Both require platform management. Tests require the environment and runtime switch to be on and consume both budgets. The test accepts no user question.
- **Usage.** One reservation charges four daily budgets atomically across API instances. They cover the deployment, account, workspace and account within the workspace. Personal keys count too. Failed calls after reservation count. A platform connection test uses only the first two budgets. [Budget and payer rules](tenant-boundaries.md#assistant) cover tiered models and local limits.
- **Local controls.** [Navigation](assistant.md#local-navigation-and-job-controls) responds to explicit user commands. Job controls stay on the platform Jobs page.
- **Output.** The API strips control characters except tabs and line breaks and caps the answer at 8,000 UTF-16 code units. The UI renders plain text.
- **Streaming.** The server reads provider events for both response formats. JSON remains the default. With `Accept: application/x-ndjson`, each line contains a provisional `delta` until a final `model` confirms success. A `code` line or disconnect before confirmation discards the partial answer in the UI. A client may already have seen earlier fragments. Once HTTP 200 has started, the terminal error code replaces the usual ProblemDetails response.
- **History isolation.** Workspace conversations require both workspace and membership identity. An operator diagnostic grant reveals no chat content.
- **Limits.** Per-user rate limit, a provider timeout (`Assistant__Timeout`, default one minute), no automatic retries, and client cancellation. The API limits each upstream response to 1 MiB, including event framing. Before streaming begins, provider failures return `424` with `assistant_provider_failed`, `assistant_provider_timeout` or `assistant_no_answer`, not `502`/`503`, so clients do not mistake them for the API being down.

## Rate Limits

- A global limit plus fixed-window policies for registration, auth, sensitive operations, admin mutations and assistant questions (10 per user per minute), partitioned by user or client IP.
- Review the defaults in `appsettings.json` for your traffic.
- Counters live in the API process, so the limits hold for [one instance](before-you-ship.md#running-more-than-one-api-instance).
- Behind a reverse proxy, configure the trusted proxy networks so rate limiting sees real client IPs. See [Before You Ship](before-you-ship.md#proxy-trust).

## Input Validation

The backend validates every request with FluentValidation, even when the frontend already did. Data Annotations on request DTOs flow into the OpenAPI spec.

## Data Protection & Audit

- **Audit trail.** Append-only `audit.AuditEvents` with JSONB metadata records logins, registration, password, role, OAuth and 2FA changes, and admin actions (constants in `AuditActions.cs`). Platform actions (job management, OAuth provider configuration, turning the help assistant on or off) record their actor and `authorityScope: "platform"`. A client that disconnects early cannot stop an event from being written, and an early disconnect during a two-factor attempt still counts towards the attempt limit.
- **Soft delete is opt-in.** `BaseEntity` gives entities you add soft-delete and audit fields (`CreatedAt/By`, `UpdatedAt/By`, `DeletedAt/By`) via an interceptor and query filter. No shipped entity uses it yet; users are hard-deleted and audit rows survive (no foreign key).
- **Restore keeps other filters active.** `BaseEntityConfiguration<T>` names the deletion filter `SoftDelete`. Give each additional [EF Core filter](https://learn.microsoft.com/en-us/ef/core/querying/filters) its own name. Use the repository to restore a single row. Filters alone cannot authorize detached or bulk writes.
- **Upgrading custom filters.** Split any anonymous combined predicate into separate named filters and let the base class handle deletion. EF rejects mixed named and anonymous filters. Calling `IgnoreQueryFilters()` without names would remove all visibility restrictions.
- **Dev config stripping.** `appsettings.Development.json` and `appsettings.Testing.json` are excluded from production Docker images.

### Data Protection key ring

Identity signs password reset, email verification and invitation tokens with the ASP.NET Data Protection key ring, stored in `auth.DataProtectionKeys` under a fixed application name that changes only when the project is renamed. Links therefore survive redeploys and validate on every instance. Changing the name or deleting the rows invalidates every outstanding link.

> **Unencrypted at rest: you decide.** Anyone who can read `auth.DataProtectionKeys` can forge Identity tokens for any user, so database read access is as sensitive as the signing key itself.

The template does not encrypt the keys because that needs a secret it cannot provision for you. To add it, chain `ProtectKeysWithCertificate` (an X.509 certificate from your secrets store, available to every instance) or a key management service such as `ProtectKeysWithAzureKeyVault` onto the `AddDataProtection()` call in `src/backend/MyProject.Infrastructure/Features/Authentication/Extensions/ServiceCollectionExtensions.cs`.

Rows written before you add encryption stay in plain text until you delete them, which invalidates the links they signed.

<details>
<summary>Rotation, retention and log levels</summary>

- **Warnings.** Unencrypted key creation logs a `No XML encryptor configured` Warning, but production filters `Microsoft.AspNetCore` below Error, so its absence there does not mean the keys are encrypted.
- **Retention.** Each rotation (every 90 days by default) adds a row, and backups keep them. Delete a row once its expiration is further in the past than your longest token lifetime.
- **Log level.** The key repository logs each key's full XML at Debug, so keep the `Microsoft.AspNetCore` Serilog override above Debug in every `appsettings*.json`. An API test covers the base settings; nothing checks `appsettings.Development.json`, which sets `Default` to Debug.

</details>

## Reporting a Vulnerability

Report security issues privately: see [SECURITY.md](../SECURITY.md).

## Deep Reference

Everything below is reference detail for contributors and API consumers.

### OAuth flow

OAuth login: a hashed, single-use state ties the provider callback to the challenge, the browser and the user that started it, then the API signs in, links or creates the account.

```mermaid
sequenceDiagram
    participant B as Browser
    participant F as SvelteKit
    participant A as API
    participant DB as Database
    participant P as OAuth provider
    B->>F: POST /api/auth/external/challenge
    F->>A: proxy request
    A->>DB: save state hash (10 min)
    A-->>F: authorizationUrl with state,<br/>state cookie (HttpOnly)
    F-->>B: authorizationUrl, state cookie
    B->>P: sign in and consent
    P-->>B: redirect to /oauth/callback
    B->>F: GET /oauth/callback
    F->>A: POST /api/auth/external/callback
    A->>A: state cookie must match the state
    A->>DB: find and mark state used
    A->>A: caller must be the one who started the flow
    A->>P: exchange code for user info
    alt login already linked
        alt not signed in
            A-->>F: tokens (sign in, unless locked)
        else signed in as that user
            A-->>F: no change
        else signed in as another user
            A-->>F: rejected
        end
    else signed in
        A->>DB: link provider
        A-->>F: linked (no new tokens)
    else provider email unverified
        A-->>F: rejected (before any email lookup)
    else email matches, unverified locally
        A-->>F: rejected
    else email matches, account has 2FA or a platform role
        A-->>F: rejected (link in Settings while signed in)
    else email matches, verified locally
        A->>DB: auto-link provider
        A-->>F: tokens (sign in, unless locked)
    else no user with that email
        A->>DB: create user (email confirmed), link provider
        A-->>F: tokens (sign in)
    end
    F-->>B: redirect to dashboard or settings
```

- **State** is random, stored only as a SHA-256 hash, valid for 10 minutes and usable once, even when callbacks arrive simultaneously.
- **State belongs to one browser and one user.** With `useCookies=true` the challenge also sets an HttpOnly `__Host-OAUTH-STATE` cookie holding the state hash, and the callback fails with `external_auth_invalid_state` unless it matches. The caller must also be exactly who started the flow: a link completes only while authenticated as the user who started it, and a sign-in never links to whoever happens to be signed in. The state is bound to the user, not to the session: logout or session revocation does not cancel a pending link, so the same user can still complete it after signing in again, until the state expires.
- **API clients.** Cookie clients pass `useCookies=true` to both the challenge and the callback, and refresh an expired session before the callback. Clients that do not use cookies send the bearer token on the callback to link, and must verify themselves that the returned state is the one they started.
- **Unverified provider email** is rejected with `external_auth_email_not_verified` before the account lookup, so the answer is the same whether or not an account exists, and it never creates an account (nobody can claim an email they have not proven). An already linked login signs in by its provider key alone and never looks at the email, so it keeps working when the provider reports the email unverified.
- **Automatic linking** requires a verified address on both sides. A workspace membership, workspace ownership or a legacy tenant role does not change this rule.
- **Two-factor authentication and platform roles.** If the account has local 2FA enabled or holds any platform role, even one without permissions, an email match cannot create a link. Sign in another way and use **Settings → Connected Accounts**. Invited users with platform roles must first use the set-password link.
- **Refusal.** The callback returns `external_auth_email_not_verified` for these protected accounts whether locked or unlocked. It keeps the invitation, issues no tokens and records `ExternalLoginFailure` with reason `signed_in_link_required`. If protection changes after the check but before the link is saved, the account concurrency stamp prevents the stale update.
- **Existing links stay trusted.** A link saved before promotion or 2FA enrollment still allows sign-in by provider key. This includes earlier automatic links. Provider sign-in relies on the provider's MFA policy and skips the local second factor. Before granting platform access, have the account holder review **Settings → Connected Accounts** and remove unwanted links. Administrators cannot inspect or disconnect another person's links through the application.
- **Provider-verified** means a per-response signal from the provider, such as an `email_verified` claim. Microsoft counts only when the ID token carries the optional claims `email` and `xms_edov` (email domain owner verified) and `xms_edov` is true, because any Entra tenant admin can set a user's mail to someone else's address (the "nOAuth" pattern); add both claims under Token configuration in the app registration. Microsoft may not issue `xms_edov` for personal Microsoft accounts, so those may never auto-link or create an account. Facebook gives no such signal, so it never auto-links or creates an account: link it in Settings while signed in, then it signs in by provider key. A new account is created only from a provider-verified email and starts confirmed.
- **Linking while signed in.** The provider is linked to your account and no new tokens are issued. If that provider login is already linked to a different user, it is rejected.
- **Credentials** are encrypted with AES-256-GCM using a configurable key and cached decrypted in memory for 5 minutes per provider. Only the enabled flag, client ID and secret are editable; scopes and endpoints are fixed in code.
- **Test connection** lets the platform operator check credentials without a real login: it sends a dummy authorization code to the provider's token endpoint and expects invalid-grant rather than a credentials error.

### Authorization error codes

All failures are ProblemDetails with the `code` below. Assigning a role at or above your level (400) is in the [admin actions diagram](#admin-actions-on-users-and-roles), and `admin_user_not_found` (404) under [User audit trail](#multitenancy-seam).

<details>
<summary>Error code table</summary>

| Rule | Code | Status |
|---|---|---|
| Caller's level not strictly above the target user's | `admin_hierarchy_insufficient` | 400 on changes, 403 on the audit-trail read |
| Ranked role, user's email unverified | `admin_email_verification_required` | 400 |
| Caller's level not strictly above the role's, or new rank not below the caller's | `roles_rank_insufficient` | 400 |
| Role grants a permission the caller lacks (update, delete, set permissions) | `roles_target_permissions_unheld` | 403 |
| New rank at or above the lowest platform role rank | `roles_rank_out_of_range` | 400 |
| Rank change on a built-in role | `roles_system_role_rank_cannot_be_changed` | 400 |
| Rank raised above the lowest level while a holder is unverified | `roles_rank_requires_verified_holders` | 400 |
| Platform permission on a tenant role | `roles_platform_permission_not_assignable` | 400 |
| Holders kept changing during a permission save; nothing changed, retry | `roles_permissions_update_conflict` | 400 |
| Role move anchor missing or a platform role | `roles_position_anchor_not_found` | 400 |
| No rank free at the chosen place, even after shifting the roles the caller manages | `roles_position_no_room` | 400 |
| Roles kept changing during a role move; nothing changed, refetch the placements and retry | `roles_position_conflict` | 400 |

</details>

### Security stamp validation

- The access token carries a SHA-256 hash of the security stamp and the sign-in's session ID. On each authenticated request, one PostgreSQL query checks the account's current stamp and its unexpired, unrevoked session. A missing account or session, an empty stamp or a mismatch fails authentication. A rotation committed before this read invalidates earlier access tokens on every updated instance.
- Changing a role's permissions or scope rotates its holders' stamps in the same transaction.
- Holders rotate in chunks, each read right before saving, so routine concurrent row changes (a failed login, for example) only retry that chunk and cannot block a change to a widely held role.
- Persistent conflicts retry the whole change from fresh rows. After the last attempt, set-permissions returns `roles_permissions_update_conflict` with nothing changed, and the startup seeder aborts naming the role.

### Refresh token concurrency

<details>
<summary>How rotation and revocation stay correct under concurrent requests</summary>

- Claiming a token and inserting its successor share one transaction. Optimistic concurrency checks on `Used`, `Invalidated` and `ReissueCount` prevent two requests from both claiming the same token. Before commit, PostgreSQL takes a shared lock on the session. A changed binding or a revoked session rolls back both writes. Keep the token-before-session lock order when adding revocation paths.
- After losing a claim, the server reloads the parent and checks the session binding again before deciding whether to issue a sibling or revoke sessions for theft. Replaying a token without a matching session cannot sign the user out of a newer session.
- A lost commit response triggers a check for the exact successor, including its hash, account and session ID. An already committed successor does not consume another sibling slot. The server withholds credentials if verification finds that the successor or session is no longer usable.
- Revocation cannot be aborted by a client disconnect: it observes no cancellation token and rotates the stamp on the database context, not through `UserManager` (which does not retry conflicts, and cancels on `RequestAborted` if you register `AspNetUserManager`).
- Stamp rotation runs even if token invalidation fails, retries on conflicts, and fails loudly (logged and thrown). A request already past token validation needs separate checks before sensitive work.
- A sign-in saves its token, then reads the account again and removes the token if the stamp changed or the account is locked. Revocation invalidates tokens both before and after it rotates the stamp, so a token saved just before the rotation is found too.
- The cleanup job deletes used tokens about 1 hour after use; a replay after that gets a plain 401 without revocation.

</details>

### Role and permission scope

- Each permission class declares its scope with `[PermissionScope]`. Global user and role management require `platform.users.*` and `platform.roles.*`. Historical tenant grants do not confer these privileges.
- A tenant role never grants a platform permission: the API rejects the assignment, and every reader of stored role claims applies `RolePermissionPolicy.Effective`, which also drops unknown values.
- The server expands the operator role into named platform permissions when it resolves live authority. A JWT supplies no permission claims.

<details>
<summary>Startup validation and revocation rules</summary>

- Startup validates role definitions, scope and rank. Only a system platform role may grant all platform permissions. Custom platform roles cannot reach the operator rank.
- Invalid stored roles (bad `Scope`, out-of-range tenant rank per `RoleRankRules`, `GrantsAllPermissions` on a tenant role) stop startup, and stored platform grants on tenant roles are revoked with an audit row. See [Database and First Start](multitenancy.md#database-and-first-start).

</details>

### Role management rules

On top of the [error code table](#authorization-error-codes):

- **Description-only edits** of a role you hold skip the level and permission checks; renames and rank changes never do.
- **A role at the lowest level** needs only `platform.roles.manage` to create, because it grants nothing.
- **Role audit.** Platform role creation, edits, deletion, permission changes and placement commit their audit events with the change. A retry after a lost commit response verifies the event for this request, actor, action and role. A failed audit insert rolls back the change.
- **Concurrent role changes.** An admin assignment writes the role's concurrency stamp with the grant. A change to rank or permissions after the checks forces the administrator to retry. This includes permission changes to built-in roles.
- **Rank is never cached.** It is read from the database on every request and lives in no token, so a rank change rotates no stamps and applies on the next request.
- **System roles** (`IsSystem`) cannot be deleted or renamed; the Superuser's permission set cannot be edited.
- You cannot grant a permission you do not hold.
- **Read models match the mutations.** The role list and detail report `canManage`, `canEditDescription`, `heldByCaller` and the first `lockReason` (rank above, rank equal, permissions not held, then `platform.roles.manage` not held) from the same pure rule the mutations enforce (`RoleManageAuthority`), so a flag never disagrees with a mutation's outcome (`RoleAuthorityParityTests`).
- **Read model bounds.** `rankRange` and the caller's `newRoleRankRange` are the bounds `roles_rank_insufficient` and `roles_rank_out_of_range` enforce; `hasUnverifiedHolders` is `true` exactly when raising the rank would fail with `roles_rank_requires_verified_holders`; `grantablePermissions` is exactly what set-permissions accepts. `missingPermissions` is listed only for a permissions lock and never contains `*` (a role that grants everything shows the reason and an empty list).
- **No operator flag, no logging on reads.** No response says whether the caller is the operator (`limitedByCeiling` only says which bound applies). Read models are uncached and never log a refusal.

### Role placement

`PUT /api/v1/admin/roles/{id}/position` (`platform.roles.manage`, `AdminMutations` rate limit) moves a custom role relative to a platform anchor; `GET /api/v1/admin/roles/{id}/placements` (`platform.roles.view`) lists the places.

- **Same rule as the move.** Both go through the pure `RolePlacementCalculator`, so every `canPlace` and `lockReason` matches the move's outcome (`RolePlacementParityTests`). The moved role passes the same checks as a rank update (system role fixed, `RoleManageAuthority`, `RoleRankRules.FindViolation`, verified holders when raised).
- **Making room.** The server shifts only whole levels whose every role the caller manages, below the caller's level and above the lowest (system, lowest-level and unmanageable roles stay fixed), down first and up only if every raised role's holders are verified. A shift never reorders or merges levels: the order is re-checked on the catalog the attempt read, and every role the move writes is re-checked against its stored row before saving.
- **One transaction.** The move runs in one serializable transaction with a single save that writes every changed role's concurrency stamp, so a concurrent assignment or re-rank of those roles conflicts; if the roles keep changing it fails with `roles_position_conflict` and nothing changes. Every changed role is audited, without PII.
- **Known limitation.** A rank set by role create or update is not serializable and can interleave with a move; when it changes a role the move does not write, the two may end up on one level. Each change still passes every rule on its own, so no one gains authority they could not already grant.

### User role-assignment read model

Use the returned role ID in `PUT` or `DELETE /api/v1/admin/users/{id}/role-assignments/{roleId}`. Both require `platform.users.assign_roles` and take no body. Names can change between viewing the list and submitting a change. The older name routes resolve the current name once and then use the same ID-based checks and writes. Assignment audit metadata includes the role ID and the name observed at lookup.

`GET /api/v1/admin/users/{id}/role-assignment` (`platform.users.view`) reports what the caller may do with one user's roles and account: the rank `relation`, both ranks, the caller's and the user's highest roles, `canManage`, `canAssignRoles`, `canManageTwoFactor`, `canViewAuditTrail`, `currentRoles` (`canRemove`, `lockReason`) and `assignableRoles` (`canAssign`, `lockReason`, `missingPermissions`).

- **Same rule as the mutations.** Flags come from `UserAssignmentAuthority`, which the assign and remove endpoints enforce (`RoleAuthorityParityTests`).
- **Caller's authority, server-side.** The server resolves platform permissions and rank from current account assignments. Workspace roles and token claims cannot grant account administration.
- **Catalog visibility.** `platform.users.assign_roles` implies seeing the catalog's ids, names, ranks, scopes and system flags in `assignableRoles` (empty without it). `missingPermissions` names a role's permissions, so it is filled only for callers who also hold `platform.roles.view`; otherwise only the reason is reported.
- **No PII.** No name, email or phone in the response.
- **Lockout stays mutation-only.** `admin_last_role_holder` is never pre-checked, because a pre-check would race the serializable lockout guard.
- **Uncached, never logs.**

### Actors in logs

- **Request events.** Once a request reaches authentication, its completion event and every event in the request's async flow carry `ActorScope` (`user` or `anonymous`) and, when authenticated, `UserId`. Recurring job events carry `ActorScope` `system`. Email and username are never added; an architecture test pins this.
- **Untagged events.** Events written upstream are not tagged, such as the unhandled-exception error (the completion event carries that exception with the same request id and trace id). Work outside the async flow is not tagged either: HybridCache cache-miss fetches (current user, OAuth credentials) lack the tags, request id and trace id.
- **Naming other users.** `{UserId}` is only the actor. An admin action's target, or the account in an anonymous flow such as token refresh, is `{TargetUserId}`. A failed audit write names its event's user as `{AuditUserId}` (the targeted account on an anonymous sign-in failure).
- **Where they show.** Structured properties exported to OpenTelemetry; the console line shows only the message.

### Metrics

The API records its own counters on the `MyProject` meter, next to the built-in ASP.NET Core, HttpClient and runtime metrics. ServiceDefaults registers the meter with OpenTelemetry, so they show in the Aspire dashboard (Metrics, the `api` resource) and in any OTLP backend you point the API at, ready for alerts. The template ships no alert rules.

| Instrument | Unit | Tags | Recorded when |
|---|---|---|---|
| `myproject.auth.login.failures` | `{attempt}` | `reason`: `unknown_user`, `no_password`, `account_locked`, `wrong_password`, `account_changed` | A password sign-in is rejected. The client gets the same answer for every reason. |
| `myproject.auth.two_factor.failures` | `{attempt}` | `method`: `authenticator`, `recovery_code`; `reason`: `challenge_invalid`, `challenge_already_used`, `challenge_locked`, `user_not_found`, `account_locked`, `wrong_code`, `code_not_saved`, `account_changed` | A two-factor sign-in step is rejected, for an authenticator code or a recovery code. |
| `myproject.auth.lockouts` | `{lockout}` | `method`: `password`, `authenticator`, `recovery_code` | A wrong password or code starts a lockout: once per lock, the attempt that also emails the owner. |
| `myproject.auth.refresh_token.reuse_detected` | `{detection}` | `reason`: `reuse` (outside the grace period), `reissue_cap` (past the sibling cap) | A refresh token presentation is treated as theft and every session of the user is revoked. |
| `myproject.jobs.executions` | `{execution}` | `job_id` | A recurring job finishes, either way. |
| `myproject.jobs.failures` | `{execution}` | `job_id` | A recurring job throws. |
| `myproject.jobs.duration` | `s` | `job_id`; `outcome`: `success`, `failure` | A recurring job finishes (histogram). |

- **Lockouts versus locked accounts.** The attempt that starts a lockout counts as a `wrong_password` or `wrong_code` failure and as one lockout. Later attempts against the locked account, including admin locks, count as `account_locked` failures and never as lockouts. A rising `account_locked` rate with flat lockouts means someone keeps trying a locked account.
- **Low cardinality, no PII.** Every tag value comes from a closed enum or constant, and tests pin the sets above. `job_id` is the id of a registered `IRecurringJobDefinition`; an id that no definition matches (a job removed in a later deploy) is never recorded.
- **Not covered.** Fire-and-forget jobs, such as email delivery, do not run through the recurring job dispatcher and record nothing. Two-factor setup and disable failures are not counted.
- **Frozen names.** Dashboards and alerts query the instrument names, tag keys and values, so treat them as a contract. Preserve the `MyProject`/`myproject` prefixes.

### Multitenancy seam

Platform and workspace authority are resolved independently. See [Multitenancy](multitenancy.md) for request scope and deployment mode.

| Site | Decides |
|---|---|
| `RequestScopeAttribute` and `UseRequestScope` | Startup checks mapped endpoint metadata. Only an authenticated and admitted workspace request enters tenant scope. |
| `WorkspaceAuthorityReader` | Requires an explicit workspace and an active membership in an active workspace. In a caller-owned transaction, an absent or mismatched workspace binding returns no authority. Approved owners receive the reviewed workspace catalog. For other members `EffectiveForWorkspace` admits only assigned grants from `workspace.members.manage`, `roles.view`, `assistant.use`, `assistant.personal_keys`, `assistant.history`, `assistant.premium` and `assistant.restricted`. Review additional permissions alongside their scoped operations. Ownership conveys no wildcard. |
| `IRoleAuthorityResolver` | Joins platform role assignments by ID for the account API, hierarchy checks and global administration. |
| `RolePermissionPolicy.Effective` | Which stored claims grant anything: defined permissions the role's scope allows. A stored `*` or unknown value grants nothing. |
| Escalation guards | `PermissionEscalationGuard` (grant only what you hold); the user assignment rule in `UserAssignmentAuthority` (act only on users you outrank, assign only roles below you whose permissions you hold), which `AdminService` enforces on every user mutation; the role authority rule in `RoleManageAuthority`, which `RoleManagementService` enforces on every role mutation. |
| Role read models | What the caller may do with each role (`GET /api/v1/admin/roles`, `GET /api/v1/admin/roles/{id}`), the caller's own rank and rank range (`GET /api/v1/admin/roles/authority`), what the caller may do with one user's roles and account (`GET /api/v1/admin/users/{id}/role-assignment`) and where the caller may move a role (`GET /api/v1/admin/roles/{id}/placements`). Read-only projections of `RoleManageAuthority`, `UserAssignmentAuthority`, `RoleRankRules` and `RolePlacementCalculator` over the resolver's authority (the caller's and the user's) in the current scope, never a separate rule. The role catalog they list comes from one loader, `RoleCatalogReader`, the one place its tenant filter goes; role detail and the role and user mutations load roles themselves, except the role move, which reads the whole catalog through the same loader ([workspace administration](multitenancy.md#where-to-manage-access)). |
| `IPlatformOperatorGuard` | Deletion, role removal and administrative lock must leave a confirmed operator without an invitation or administrative lock. Each transaction locks `auth.AdministrativeLocks` before reading a snapshot. Every lock wait in it is bounded to 5 seconds, after which the request fails with a retryable 409 and changes nothing. Failed-login throttling never writes that table. Ordinary unlock requires a higher rank and `platform.users.manage` and cannot recover an administratively locked operator. An unreconciled operator lockout beyond the configured automatic throttle also blocks ordinary unlock. Complete offline reconciliation first. |
| `AccountDeletion` and `AccountMembershipGuard` | Self-delete and admin delete refuse a workspace owner until ownership is transferred, and remove the account's other memberships in the same serializable transaction. The deletion audit event is mandatory. A failed insert rolls back deletion, and retries verify the event ID to distinguish a lost commit response from a different request deleting the account. |
| `PermissionEvaluator` | Whether held claims cover a required permission, honoring the wildcard. |

Rules across them:

- **One operator test.** `RoleAuthorityRules.IsPlatformOperatorRole` (`Platform` scope and `GrantsAllPermissions`) is the only definition; `GrantsAllPermissions` alone grants nothing.
- **Separate scopes.** Global role assignments cannot grant workspace membership or local permissions. Local roles cannot authorize global actions.
- **Wildcard.** Neither access tokens nor role responses grant a wildcard. The account API lists effective named platform permissions.
- **Rank.** Resolve platform rank and workspace rank separately. Never compare ranks from different scopes.
- **User audit trail.** `GET /api/v1/admin/users/{id}/audit` (`platform.users.view`) returns 404 (`admin_user_not_found`) for an unknown or deleted user, always allows your own trail, and otherwise requires a rank strictly above the user's (403, `admin_hierarchy_insufficient`).
- **Audit log.** `GET /api/v1/admin/audit` (`audit.view`, platform scope) reads every user's events, so it skips the per-user rank check and is never reachable through `platform.users.view`. Filters (actor, action, target type and id, inclusive `from`/`to`) combine with AND; events are newest first with the id breaking ties. Workspace events have a separate owner-only audit endpoint.
- **Workspace roles.** Owners manage local role definitions and [delegated member access](multitenancy.md#workspace-role-levels-and-delegation). Changing a role never updates another workspace’s grants.
- **Recovery authority.** An operator can lock the last owner and nominate another verified account without a second approver. Treat operators as trusted for [ownership recovery](tenant-boundaries.md#recovering-a-locked-account) and review both audit records.
- **Operator elevation.** [Audited diagnostics](tenant-boundaries.md#operator-diagnostics) expire after 15 minutes. They reveal aggregate counts without granting membership or access to workspace content.
- **No ad-hoc operator bypass.** No authority decision checks a role name or lets the operator skip a check, and `UserAuthority` has no "is operator" flag.

See [workspace roles and operator elevation](tenant-boundaries.md#who-owns-what).

---

Back to the [README](../README.md) / [docs index](../README.md#documentation).
