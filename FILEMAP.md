# File Map

Couplings that a search for the changed symbol does not find: "when you change X, also update Y".

- **Inclusion test:** if grep, the compiler or a test in the same project finds it, it does not belong here.
- **Row format:** key the row on a file or symbol, list the consumers, say why grep misses them. One coupling per row, at most 300 characters, no rationale.
- Before you change a file or symbol with a row, follow the row and update the consumers in the same commit.
- Conventions live in `.claude/rules/`, procedures in the skills (`.claude/skills/`). A row never repeats them. Type regeneration is `/gen-types`.

`#lib/` is `src/frontend/src/lib/`.

## Wire contracts and stored strings

| When you change | Also update (why grep misses it) |
|---|---|
| `ErrorMessages.cs` (a code) | Clients match the literal string. Search the old code, not the constant, in `src/frontend/src`: `role-placement.ts`, `role-errors.ts`, `reset-password.ts`, `roles.ts`, `OAuthProviderCard.svelte`, `src/frontend/src/routes/(public)/oauth/callback/+page.svelte` |
| `ErrorMessages.Auth.NotAuthenticated` | `AUTH_CHALLENGE_CODES` in `#lib/auth/middleware.ts` (refresh and replay key on the literal code) |
| `CookieNames` | `REFRESH_TOKEN_COOKIE` in `#lib/auth/index.ts` (repeats the literal cookie name) |
| `RoleScope` | Stored in `Roles.Scope`; literals in `isPlatformScope` (`#lib/utils/roles.ts`) and `adminRoutes`; a new value needs a place in `adminScopes` (`#lib/config/routes.ts`, not checked for completeness) |
| `RoleLockReason`, `RolePlacementLockReason`, `RoleAssignmentLockReason`, `UserHierarchyRelation` | Serialized by name into a closed OpenAPI enum: a new value affects clients. Copy in `role-ladder.ts`, `role-placement.ts` and `role-assignment.ts` (`#lib/utils/`), `admin_roles_reason*` keys |
| `JobRunOutcome` | Serialized by name into a closed OpenAPI enum: a new value affects clients. Restated in the `LastRunOutcome` docs of both job responses (reach the spec); label and badge in `#lib/utils/jobs.ts` fall back to unknown |
| `AssistantAvailability` | Serialized by name into a closed OpenAPI enum: a new value affects clients. Copy in `describeAvailability` (`#lib/components/assistant/assistant-availability.ts`) with `admin_assistant_status_*` keys in every locale |
| `AuditAuthorityScopes`, `AuditTargetTypes` | Stored in `audit.AuditEvents`, so existing values are frozen. `HIDDEN_METADATA_KEYS` in `#lib/utils/audit.ts` repeats the `authorityScope` key; a new target type needs `AUDIT_TARGET_TYPES` and an `audit_targetType_*` label there |
| `LogPropertyNames`, `ActorScopes` | Nothing to update: external log queries filter on these names and values, so they are frozen |
| `AuthenticationMetrics`, `JobMetrics` (names, tag keys and values) | The metrics table in `docs/security.md`. External dashboards and alerts query them, so they are frozen |
| `ApplicationMeter.Name` | The `AddMeter("MyProject")` literal in `ConfigureOpenTelemetry` (`MyProject.ServiceDefaults/Extensions.cs`), which does not reference Infrastructure |
| `EmailDeliveryJob`, `ExecuteJobAsync` | Hangfire stores the type, method and parameters: jobs queued before a deploy fail after a rename or signature change |
| `EmailTemplateModels.cs`, `EmailTemplateNames.cs` | `Templates/*.liquid`: properties are read as snake_case variables and names are file names (an unknown variable renders empty) |

## Backend invariants across classes

| When you change | Also update (why grep misses it) |
|---|---|
| `RefreshToken` | `IsUsed`, `IsInvalidated` and `ReissueCount` are concurrency tokens: a new tracked update must handle `DbUpdateConcurrencyException` or go through `RefreshTokenRevocationExtensions` |
| `TwoFactorChallenge` | `IsUsed` and `FailedAttempts` are concurrency tokens: a new tracked update must handle `DbUpdateConcurrencyException`, as `ReserveChallengeAttemptAsync` and `TryClaimChallengeAsync` do |
| `RefreshToken`, `TwoFactorChallenge`, `UserSession` (a new sign-in path) | Use `TrySaveIssuedAsync` to save a new session alongside its first token. It relies on `RevokeUserSessionsAsync` closing challenges and invalidating tokens again after it rotates the stamp |
| `RefreshTokenRevocationExtensions` | `TokenSessionService` and `AdminService` each wrap `RevokeUserSessionsAsync`: a new path that ends sessions must call it too, never its own update. A path that must end sessions atomically with its own change (`AdminService.LockUserAsync`) instead takes the platform operator gate and then `LockUserRowAsync` before any other read in a READ COMMITTED transaction and calls `InvalidateUserRefreshTokensAsync`, `InvalidateTwoFactorChallengesAsync` and `RevokeUserSessionRecordsAsync` inside it, evicting caches after the commit |
| `MaxReuseGracePeriod` | Must stay below `ExpirationGracePeriod` in `ExpiredRefreshTokenCleanupJob`, or cleanup deletes tokens that reuse detection still needs |
| `CreateUserFromExternalAsync` | `AuthenticationService.Register` and `AdminService.CreateUserAsync` hold the same create-in-one-transaction code: fix all three together |
| `OriginValidationMiddleware` (`UnsafeMethods`) | The same method list in `PipelineResponsesOperationTransformer` and `UNSAFE_METHODS` in the frontend proxy `src/frontend/src/routes/api/[...path]/+server.ts` |
| HTTP actions and minimal endpoints | Declare one `RequestScope` per action. Keep `RequestScopeValidation`, `RequestScopeTests`, `WorkspaceAdmissionTests`, `WorkspaceScopeValidationTests`, `TenancyTests` and `docs/multitenancy.md` in sync. |
| `MyProject.WebApi/Program.cs` (pipeline order) | Order is pinned only by tests: `RequestLogEnrichmentMiddlewareTests`, `LoggerProviderTests`, `RequestScopeTests`, `AuthenticationDefaultsTests`, `DatabaseInitializationLoggingTests`. Log tags also need `FromLogContext` in `appsettings.json` |

## Backend to frontend

| When you change | Also update (why grep misses it) |
|---|---|
| `ToPublicPermissions` | `hasPermission` in `#lib/utils/permissions.ts` is an exact match, so `/users/me` must keep expanding `*` |
| `RoleManageAuthority`, `UserAssignmentAuthority`, `RolePlacementCalculator` | The frontend shows their flags and never re-derives them: a new condition needs a flag or reason. `RoleAuthorityParityTests` and `RolePlacementParityTests` compare flags with mutations |
| `GetUserAuditTrailAsync` (who may view) | `GetUserRoleAssignmentAsync` repeats the rule as `CanViewAuditTrail`, which gates `AuditTrailCard.svelte` |
| `ErrorType` (a value or its status code) | `ProblemFactory` maps it and `ErrorTypeTests` pins the values. Never map a business failure to 502 or 503: `#lib/api/backend-monitor.ts` and `#lib/api/mutation.ts` treat those as the API being offline (dependency failures use 424) |
| `ProblemFactory` (response shape) | `ProblemDetailsSchemaTransformer` describes the shape by hand; `#lib/api/error-handling.ts` parses it |
| `AdminUserQueryExtensions` (searched fields) | The `search` description on `ListUsersRequest` (reaches the spec) and the `admin_users_searchByNamePlaceholder` text |
| `AppRoles.cs` (built-in ranks) | The numbers are restated in the `Rank` docs of `AdminRoleOutput`, `RoleDetailOutput`, their responses and `CreateRoleRequest` (reach the spec), test fixtures, rules and docs: search the old value |
| `RoleRankRules` | The range is restated in the column comment of `ApplicationRoleConfiguration` and the `Rank` docs |
| `RegisterRequestValidator` (password rules) | The other new-password validators, `opt.Password` in the authentication `ServiceCollectionExtensions.cs`, `passwordRules` in `#lib/schemas/auth.ts` |

## Config and infra

| When you change | Also update (why grep misses it) |
|---|---|
| `EmailOptions`, `FileStorageOptions`, `CaptchaOptions` or any other options class (rename a property) | Bound by string: the key in every `appsettings*.json`, the double-underscore names in `MyProject.AppHost/Program.cs` and `docs/before-you-ship.md` |
| `JobSchedulingOptions` (`Enabled`) | `AddEmailServices` reads the string key `JobScheduling:Enabled` to choose queued or direct email |
| `MyProject.AppHost/Program.cs` | Resource `Database` is `ConnectionStrings:Database`. Local ports, credentials and bucket are repeated in `appsettings.Development.json`. Check publish inputs in `docs/before-you-ship.md`. Check `API_URL` and `TURNSTILE_SITE_KEY` in `src/frontend/.env.example` |
| AppHost `launchSettings.json`, `Program.cs` (port offsets) | `docs/development.md` (Services and ports), `docs/troubleshooting.md`, `src/frontend/e2e/support/environment.ts` (MailPit) |
| `DatabasePreparation:InitializeMultipleWorkspaces` (AppHost forwarding, preparation semantics) | `docs/enable-multiple-workspaces.md` |
| `MyProject.WebApi.csproj` (new non-production appsettings file) | `CopyToPublishDirectory="Never"` under `StripDevConfig` and the hard-coded `rm -f` list in the backend `Dockerfile` |
| `AddPersistedDataProtection` | A new application name or store invalidates every outstanding email link: `docs/security.md` (Data Protection key ring). Every `appsettings*.json` must keep the `Microsoft.AspNetCore` override above Debug, which logs the keys |
| `HealthCheckExtensions.cs` (paths) | `src/frontend/src/routes/api/health/+server.ts`, `HealthProbe/Program.cs` and the trace filter in `MyProject.ServiceDefaults/Extensions.cs` (literal paths) |
| PostgreSQL test fixture paths (`src/backend/tests/Postgres/`, `MyProject.Component.Tests/Fixtures/*Postgres*.cs`, `src/backend/database/workspace-directory-row-security.sql`) | The `Compile Include` and artifact `None Include` links in the component and API test `.csproj` files |
| New EF table or changed schema | Classify the exact mapping in `Persistence/TableOwnership.cs`. Review runtime grants, owner policy installer, startup verifier and [extension checks](docs/tenant-boundaries.md#adding-a-mapped-table) |
| Workspace grants and delegation | `RolePermissionPolicy.WorkspaceGrants` also defines automatic owner access. Check `WorkspaceAuthorityReader`, `WorkspaceDelegation`, permission labels, the authorization matrix in `docs/multitenancy.md` and `WorkspaceHierarchyApiTests`. Keep legacy `CutoverGrants` aligned with `workspace-cutover.sql`. |
| `workspace-directory-row-security.sql` (policy names, tables or version) | Its version line and policy comments, the managed policy list, the runtime contract in `verify-workspace-directory.sql`, `WorkspaceDirectorySchema.Tables` and `docs/tenant-isolation-tests.md` (Directory policies) |
| `workspace-invitation-row-security.sql` (policy names, settings or version) | `verify-workspace-invitations.sql`, the managed policy list and marker in `expired-invitation-cleanup.sql` and `docs/expired-invitation-cleanup.md`, the `app.invitation_owner` and `app.invitation` keys in `DirectoryTransaction`, the embedded resource names, `WorkspaceDirectorySchema.InvitationPolicies`, `docs/tenant-isolation-tests.md` (Invitation tests) |
| `workspace-audit-row-security.sql` | `verify-workspace-audit.sql`, the embedded resource names, `WorkspaceDirectorySchema`, append-only grants in `DatabasePreparationQueries`, `docs/tenant-isolation-tests.md` |
| Ownership checks or public application tables | Update the explicit public table list in `owner-transfer.sql`, `docs/owner-transfer.md` |
| Owner preparation or migrations | AppHost run and publish connections, `RuntimeDatabaseVerifier`, `docs/before-you-ship.md`. Forced row security makes unscoped owner data migrations fail. |
| `CorsOptions` (allowed origins) | `ALLOWED_ORIGINS` for the frontend proxy: a separate list with the same purpose |

## Frontend only, not type-checked

| When you change | Also update (why grep misses it) |
|---|---|
| `AppSidebar.svelte`, `CommandPalette.svelte`, `ContentHeader.svelte` | Each other: non-admin entries, labels and breadcrumb segments are three hand-kept lists |
| `TurnstileWidget.svelte` or any new third-party origin | `script-src` and `frame-src` in `src/frontend/vite.config.ts` (blocked only at runtime) |
| `#lib/config/routes.ts` (new protected path) | `Disallow` list in `src/frontend/src/routes/robots.txt/+server.ts` (nothing references it) |
| `#lib/utils/navigation-focus.ts` | A new layout or error page needs exactly one `MAIN_CONTENT_ID` target with `tabindex="-1"`; `base.css` repeats the id as `#main-content` |
| `#lib/utils/form-draft.ts` | Never list contact details or secrets in `fields`. Drop `removeLegacyFormDrafts` and its call in the root `+layout.svelte` once legacy drafts have expired |
| `#lib/utils/form-recovery.ts` | A new flow in which the user ends the session must call `clearAllFormEdits`; a new form keeps contact details and access changes out of `session` |

<!-- {INIT_TEMPLATE} -->

### Template checks

- Password rules, ports and workspace preparation affect `init.sh`, `init.ps1`, `.init/overlay/`, `docs/initialization.md` and `.github/workflows/init-scripts.yml`. Keep both scripts in sync. Update `.init/cleanup.txt` for template-only files including dated sessions, captures and overlay sources.
- Check the init workflow paths filter for PostgreSQL fixture moves. Update policy counts, versions and owner setup in `upgrade-verify.sh` for schema or row policy changes and the inventory in `owner-transfer-verify.sh` for ownership changes. Both live in `.claude/skills/init-verify/scripts/`.

<!-- {INIT_END} -->

## Code to docs

Docs restate these in prose, without the symbol names. Sections are in parentheses.

| When you change | Also update |
|---|---|
| `AdministrativeLock`, `OwnershipRevocation`, `PlatformOperatorGuard`, `RoleAuthorityRules`, session revocation and `AdminLockUser` receipts | `src/backend/database/legacy-lock-*.sql`, `offline-operator-recovery.sql`, `AuditService`, `docs/offline-operator-recovery.md`, `docs/legacy-lock-reconciliation.md`, `docs/before-you-ship.md`, `.claude/rules/backend.md` |
| `RoleAuthorityRules`, `RolePermissionPolicy`, `IRoleAuthorityResolver`, `IPlatformOperatorGuard`, `PermissionEvaluator`, `TenantScope`, `ITenantContext` | `docs/security.md` (Multitenancy seam), `docs/multitenancy.md` (What Is in Place), `docs/architecture.md` (Authority and Tenancy) |
| `RoleManagementService`, `AdminService`, `RoleCatalogReader`, `AdminRoleResponse`, `RoleDetailResponse` | `docs/security.md` (Role management rules, Role placement, User role-assignment read model), `docs/multitenancy.md` (API Consumers) |
| `SeedRolesAsync`, `ValidateRoleDefinitions` | `docs/multitenancy.md` (Database and First Start, Operations), `docs/security.md` (Role and permission scope), `docs/troubleshooting.md` (Permission changes not taking effect) |
| `AppRoles.Definitions` (new platform role) | "Superuser is the only platform role" in `docs/architecture.md` (Authority and Tenancy), `docs/multitenancy.md` (Direction), `docs/features.md`, `docs/troubleshooting.md` (Which user should I log in as?) |
| `AuthenticationService`, `TokenSessionService`, `RefreshTokenOptions` | `docs/security.md` (Sign-in and Sessions, Two-Factor Authentication, Refresh token concurrency) |
| `SecurityStampRotationExtensions`, `CommitRoleChangeAsync` | `docs/security.md` (Security stamp validation) |
| `RequestLogEnrichmentMiddleware`, `UseSerilogRequestLogging` | `docs/security.md` (PII Compliance, Actors in logs), `docs/multitenancy.md` (Operations) |
| `AddEmailServices`, `EmailDeliveryJob` (routing, retries) | `docs/before-you-ship.md` (Email), `docs/features.md` |
| `HybridCache`, `CacheKeys` (new in-process state) | `docs/before-you-ship.md` (Running More Than One API Instance) |
| `AuditEvent`, `ApplicationUser` (stored personal data) | `docs/before-you-ship.md` (Privacy and User Data) |
