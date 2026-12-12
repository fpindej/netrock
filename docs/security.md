# Security - Not an Afterthought

> Back to [README](../README.md)

NETrock is built **security-first**. Every decision defaults to the most restrictive option, then selectively opens what's needed.

## Authentication & Session Security

- **JWT in HttpOnly cookies** - tokens never touch JavaScript, immune to XSS theft
- **Refresh token rotation** - single-use tokens with automatic family revocation on reuse detection (a replayed token revokes all sessions for that user). Claiming a token and inserting its successor happen in one transaction guarded by optimistic concurrency (`Used`, `Invalidated`, `ReissueCount`), so two simultaneous refreshes can never both rotate the same token and a concurrent revocation can never miss the successor. Replay detection only lasts as long as used tokens are retained: the cleanup job deletes them about 1 hour after use, after which a replayed token is simply not found (401, no family revocation)
- **Reuse grace period** - a token re-presented within `Authentication:Jwt:RefreshToken:ReuseGracePeriod` (default 30 seconds, 0 - 2 minutes, `0` disables) of its first use is treated as a benign concurrent refresh (multiple tabs, SSR plus browser) and gets a sibling token instead of triggering revocation. The cap of 5 siblings is per token: every successor and sibling is a new token with its own window and its own cap, and presenting a token past its window or cap revokes all sessions. This is the standard "reuse interval" tradeoff. All tokens in a lineage share the original absolute expiry (no session is ever extended) and are killed by any revocation (logout, password change, admin lock, reuse detection). Once started, revocation (logout, password change or reset, admin lock, reuse detection) cannot be aborted by a client disconnect: it observes no cancellation token and rotates the security stamp directly on the database context rather than through `UserManager`, whose web implementation cancels on `RequestAborted`. The stamp rotation runs even if refresh token invalidation fails, is retried on concurrency conflicts, fails loudly (logged and thrown) rather than silently, and the cached stamp is always evicted
- **Security stamp validation** - permission changes propagate to active sessions via SHA-256 hashed stamps in JWT claims, cached in-process for performance. Changing a role's permissions or scope rotates its holders' stamps in the same transaction, so both commit or neither does. Holders are rotated in chunks, each read right before it is saved, so a holder's row changing concurrently (a failed login, for example) only makes its chunk be read and saved again, and routine holder traffic cannot block a change to a widely held role; when a chunk or the role itself keeps conflicting, the change is retried from fresh rows, and after the last attempt set-permissions answers `roles_permissions_update_conflict` with nothing changed, while the startup seeder aborts naming the role
- **Soft refresh** - role/permission changes invalidate access tokens but preserve refresh tokens, so users silently re-authenticate instead of getting force-logged-out
- **Remember me** - persistent refresh tokens with configurable expiry (default 7 days), non-persistent sessions (default 24 hours) cleared on browser close

## Two-Factor Authentication

- **TOTP-based** - standard RFC 6238 time-based one-time passwords, compatible with any authenticator app (Google Authenticator, Authy, 1Password, etc.)
- **Challenge token flow** - login returns a short-lived challenge token instead of full auth; client must submit valid TOTP code to complete authentication
- **Recovery codes** - 10 single-use recovery codes generated during setup, each usable exactly once for account recovery if the authenticator is lost
- **Admin disable** - admins with `users.manage_2fa` permission can disable 2FA for locked-out users, with automatic session revocation and notification email to the user
- **OAuth bypass** - OAuth logins skip 2FA verification since the identity provider has already authenticated the user

## OAuth / External Login Security

- **Manual code exchange** - NETrock implements the OAuth 2.0 authorization code flow directly via `HttpClient`, not ASP.NET middleware. This gives full control over token exchange, error handling, and user linking
- **State token CSRF protection** - every OAuth flow starts with a cryptographic state token stored in the database. The callback validates the token and immediately marks it as consumed to prevent replay
- **TOCTOU hardening** - state token consumption uses `UPDATE ... WHERE consumed = false` with row-count verification to prevent time-of-check/time-of-use race conditions
- **AES-256-GCM encrypted credentials** - OAuth provider client secrets are encrypted at rest using AES-256-GCM with a configurable encryption key. Credentials are only decrypted in-memory during the OAuth flow
- **Auto-link by verified email** - when a user signs in with an OAuth provider, the system links the external account to an existing local account if the email matches and is verified. No duplicate accounts
- **Test connection** - the platform operator can validate OAuth provider credentials without a real user login. The test sends a dummy authorization code to the token endpoint and verifies the provider responds with the expected error (invalid grant) rather than a credentials error
- **Per-provider configuration** - each provider is independently configurable (client ID, secret, scopes, endpoints) and can be enabled/disabled from the admin UI without a redeploy

## Authorization & Access Control

- **Permission-based authorization** - atomic permissions (`users.view`, `users.manage`, `roles.manage`, ...) enforced on every endpoint via `[RequirePermission]`
- **Role hierarchy protection** - rank-based via role metadata (`auth.Roles.Rank`: Superuser 300 > Admin 200 > User 100; custom roles default to 0 and can be ranked from 0 up to below the lowest platform role rank, 299 today), with privilege escalation prevention (can't assign roles at or above your own rank, can't give a role a rank at or above your own, can't grant permissions you don't have). Assigning a role ranked above 0, built-in or custom, through the admin API (`POST /api/v1/admin/users/{id}/roles`) requires the user's email to be verified (`admin_email_verification_required`); registration still gives new, unverified accounts the `User` role. A role cannot be raised above 0 while a user holding it has an unverified email (`roles_rank_requires_verified_holders`, 400)
- **Self-protection rules** - can't lock your own account, can't delete yourself, can't remove your own roles
- **System role guards** - roles flagged `IsSystem` cannot be deleted or renamed; a platform operator role (`Scope` = `Platform` and `GrantsAllPermissions`, the Superuser) receives a single wildcard `permission: *` claim at token generation instead of stored permissions, and its permission set cannot be edited. `GrantsAllPermissions` on a tenant role grants nothing, and startup aborts while a stored tenant role carries it
- **Role and permission scope** - every role is `Tenant` or `Platform` scope, and every permission class declares its scope with `[PermissionScope]` (`jobs.*` and `oauth_providers.*` are platform-scope, `users.*` and `roles.*` tenant-scope). Custom roles are always tenant-scope, and startup refuses to run while a stored role's `Scope` is anything but exactly `Tenant` or `Platform`. A tenant role never grants a platform permission: the API rejects the assignment (`roles_platform_permission_not_assignable`), every reader of stored role claims applies one filter (`RolePermissionPolicy.Effective`) that also drops unknown values, and startup revokes any such grant left in the database, rotating the holders' security stamps, recording one `SystemRevokePlatformPermissions` row per role in `audit.AuditEvents` (no endpoint returns these rows) and logging one Warning per role to the console and OpenTelemetry
- **Validated role definitions** - startup fails unless no role definition has a negative rank, only platform roles grant all permissions, every platform role is a system role ranked above every tenant role, the platform operator role carries the highest rank of all roles, and no tenant role lists a platform permission among its defaults. It also fails while a stored tenant role, such as a custom role edited by hand in the database, has a negative rank or one at or above the lowest platform role rank (`RoleRankRules`), because platform roles must outrank every tenant role (a higher tenant rank would let its holders manage a platform operator) and the API never stores a negative rank
- **Lockout protection** - no operation may leave the system with zero users holding a platform operator role
- **Single permission check** - `PermissionEvaluator` (Application layer) is the only code that decides whether held permissions cover a required one: the `[RequirePermission]` policy handler and `IUserContext.HasPermission` delegate to it, and so do the escalation guard and role management. The other authority sites are listed below
- **Frontend mirrors backend** - route guards, nav filtering, and conditional rendering use the same permission claims, but the backend is always authoritative

### Multitenancy seam

NETrock runs as a single tenant, but authority is built so a tenancy layer can scope it in a few places without changing their callers. The direction, the upgrade note and the roadmap are in [Multitenancy](multitenancy.md).

Every authority decision goes through one of these sites:

| Site | Decides |
|---|---|
| `IRoleAuthorityResolver` | A user's roles, hierarchy rank and permissions in a `TenantScope`, joining role assignments to roles by id, never by name. Tokens, `/users/me`, the hierarchy checks, the escalation guard and role management read it. A scope other than single-tenant or system resolves no authority |
| `RolePermissionPolicy.Effective` | Which stored role claims grant anything: defined permissions that the role's scope allows. A stored `*` or unknown value grants nothing |
| Escalation guards | `PermissionEscalationGuard` (you grant or assign only permissions you hold), the user hierarchy check in `AdminService` and the role authority rule in `RoleManagementService` |
| `IPlatformOperatorGuard` | The lockout invariant, checked before and after the change inside the same serializable transaction (self-delete, admin delete, role removal) |
| `PermissionEvaluator` | Whether held permission claims cover a required permission, honoring the wildcard |

Rules that hold across them:

- **One operator test** - `RoleAuthorityRules.IsPlatformOperatorRole` (`Platform` scope and `GrantsAllPermissions`) is the only definition of the platform operator; `GrantsAllPermissions` alone grants nothing
- **Role scope and permission scope** - roles and permissions share the `Tenant` and `Platform` scopes, but not symmetrically: a platform-scope permission is effective only on a platform role, while a tenant-scope permission can be granted by a role of either scope. Platform scope operates the deployment and stays global; tenant scope is what becomes per tenant
- **Wildcard** - `*` is synthesized only for a platform operator role and is never stored. The access token is the only API output that carries it: `/users/me` expands it to the full permission list and no role response contains it, so the frontend, whose permission check is an exact match, never sees it
- **Rank** - a user's hierarchy rank is the highest rank among all their roles, platform and tenant combined (0 without roles), and every rank comparison reads it. Platform roles outrank every tenant role. Nobody outranks the Superuser, so the API never assigns that role: operators come from `Seed:Users`
- **Role management** - updating, deleting or setting the permissions of a role requires a rank strictly above the role's (`roles_rank_insufficient`, 400) and holding every permission the role grants (`roles_target_permissions_unheld`, 403). A description-only edit of a role you hold is exempt; a rename or a rank change never is. A custom role's new rank, on create or update, must also be strictly below the caller's rank (`roles_rank_insufficient`, 400) and inside the tenant range, at least 0 and below the lowest platform role rank (`roles_rank_out_of_range`, 400); a built-in role's rank is fixed (`roles_system_role_rank_cannot_be_changed`, 400). Raising a role above 0 requires every user holding it to have a verified email (`roles_rank_requires_verified_holders`, 400), the rule role assignment applies to a ranked role; every assignment of a custom role writes the role's concurrency stamp, so an assignment and a concurrent re-rank of that role make one of the two requests fail instead of an unverified user slipping past this check or an assignment resting on a rank that was just raised. Creating a role at rank 0 needs only `roles.manage`, because it carries no hierarchy authority and grants nothing. Rank is resolved from the database on every request and is in no token or cache entry, so a rank change rotates no security stamps and takes effect on the next request. The role detail's `canManage` and `canEditDescription` apply the same rule
- **User audit trail** - `GET /api/v1/admin/users/{id}/audit` (`users.view`) returns 404 (`admin_user_not_found`) for an unknown or deleted user, always allows your own trail, and otherwise requires a rank strictly above the user's (403, `admin_hierarchy_insufficient`)
- **System role permission sets** - editing the permission sets of the `Admin` and `User` system roles is classified as a platform action, because those roles become templates shared by every tenant. This is documented only: today the role management rule alone governs it, so an `Admin` granted `roles.manage` can still edit `User`
- **Operator elevation** - today the wildcard covers every permission and a platform rank outranks every tenant role. With tenants, an operator acting inside a tenant needs an explicit, audited "acting in tenant X" elevation, and so does the holder of any other platform role before that role's rank or the tenant-scope permissions it grants apply there. The check for the wildcard belongs in `PermissionEvaluator`. The check for platform ranks and for the tenant-scope permissions of other platform roles belongs in the resolver, which still sees which role grants a permission, while the evaluator receives one merged set. Neither belongs in individual services
- **No ad-hoc operator bypass** - authority flows only through the evaluator, the resolver and the guards: no authority decision checks a role name or lets the operator skip a check, and `UserAuthority` deliberately has no "is operator" flag

## PII Compliance

- **`users.view_pii` permission** - personal data (email, phone) is only visible to users with this specific permission. All other users see masked values
- **Server-side masking** - PII is masked at the API layer, not the frontend. `j***@g***.com` for emails, `***` for phone numbers. No PII leaks through the API regardless of client
- **Self-view exemption** - users can always see their own data
- **No PII oracles** - masking covers what a caller can infer, not just what is shown. Without `users.view_pii`, the admin users search matches only first and last name and the list is ordered by last name, first name and id, so neither the result count nor the row order reveals whether an email has an account (`AdminUserQueryExtensions`)
- **No PII in logs, URLs, or errors** - email addresses, tokens, and personal data are never included in log output, URL parameters, or error responses
- **Actors in logs by id only** - once a request reaches authentication, its request-completion event and every event written in the request's async flow further down the pipeline carry `ActorScope` (`user` or `anonymous`) and, when authenticated, the caller's `UserId`; events written in a recurring job's async flow carry `ActorScope` `system`. The email and username are never added (an architecture test pins that the enrichment reads only the user id), and the completion event's `RequestPath` leaves out the query string, which can carry PII such as an admin user search term. Events written upstream are not tagged, such as the error logged for an unhandled exception; the completion event also carries that exception and shares its request id and trace id. Work that leaves the async flow is not tagged either: on a cache miss, HybridCache runs the fetch (the current user, OAuth provider credentials) outside it, so its events, such as a failed database query, carry neither the tags nor the request's id and trace id. A message that names its own `{UserId}` keeps it as the event's subject (the target of an admin action, or the account of an anonymous flow such as token refresh), so the caller there is its `CallerUserId` or the completion event's `UserId`. The tags are structured properties, exported to OpenTelemetry; the plain console line shows only the message

## Transport & Headers

- **CORS production safeguard** - startup guard rejects `AllowAllOrigins` in non-development environments
- **CSP with nonce mode** - script-src locked down, Turnstile CAPTCHA whitelisted explicitly
- **Security headers on every response** - `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy`, `Permissions-Policy`, HSTS in production
- **CSRF protection** - Origin header validation in the SvelteKit API proxy for all state-changing requests

## Rate Limiting & Input Validation

- **Rate limiting** - global + per-endpoint policies (registration has stricter limits), configurable per environment, with IP and user partitioning
- **Visible feedback** - rate-limited actions show countdown timers ("Wait Xs") instead of silently failing
- **Input validation everywhere** - FluentValidation on backend (even if frontend already validates), Data Annotations flowing into OpenAPI spec

## Data Protection & Audit

- **Full audit trail** - append-only `AuditEvents` table with JSONB metadata, action constants covering login, registration, password changes, role modifications, OAuth connections, 2FA changes, and admin actions. Platform actions (background job management, OAuth provider configuration) record their actor and `authorityScope: "platform"` in the metadata
- **Soft delete** - nothing is ever truly gone, every mutation tracked with who/when audit fields (`CreatedAt/By`, `UpdatedAt/By`, `DeletedAt/By`)
- **Dev config stripping** - `appsettings.Development.json` and `appsettings.Testing.json` excluded from production Docker images

## Reporting a Vulnerability

Found a security issue? Please report it privately - see [SECURITY.md](../SECURITY.md) for the full disclosure policy.
