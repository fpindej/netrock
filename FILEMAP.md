# File Map - Change Impact Reference

Quick-reference for "when you change X, also update Y" and "where does X live?"

> **Rule:** Before modifying any existing file listed here, trace its impact row. If a change affects downstream files, update them in the same commit (or same PR at minimum).

---

## Top 5 Most Common Changes

| Change | Must also update |
|---|---|
| **Add/change domain entity property** | EF config → migration → Application DTOs → WebApi DTOs → mapper → `pnpm run api:generate` → frontend |
| **Add backend endpoint** | Controller + DTOs + validator + mapper → `pnpm run api:generate` → frontend types → frontend calls |
| **Change WebApi response DTO** | Mapper, `Api.Tests/Contracts/ResponseContracts.cs`, `pnpm run api:generate`, frontend components |
| **Add permission** | `AppPermissions.cs` (in a class carrying `[PermissionScope]`) → `[RequirePermission]` → seed via `DefaultPermissions` in `AppRoles.Definitions` (platform-scope permissions only on platform roles) → frontend `permissions.ts` → page guards; for an admin page, an `adminRoutes` entry (path, permission, `scope` equal to the permission class's `[PermissionScope]`) + `adminPageNav` label and icon, from which the sidebar and command palette list it |
| **Add i18n key** | Add to the correct feature file in all locale directories under `messages/` |

---

## Change Impact Tables

### Backend Changes

| When you change... | Also update... |
|---|---|
| **Domain entity** (add/rename property) | EF configuration, migration, Application DTOs, WebApi DTOs, mapper, frontend types (`pnpm run api:generate`) |
| **Domain entity** (add enum property) | EF config (`.HasComment()`), `EnumSchemaTransformer` handles the rest automatically |
| **`ErrorMessages.cs`** (Shared - add/rename `Error` entry) | Service that uses it; `ErrorMessagesTests` (code must be `{nested_class}_{field_name}` snake_case, except the `FrozenRenamedCodes` map of renamed constants whose wire code is frozen); frontend `ErrorMessagesByCode` maps keyed on the code (renaming a code is a breaking API change) |
| **`ErrorMessages.Auth.NotAuthenticated`** / **`ErrorMessages.User.NotAuthenticated`** (frozen codes `auth_not_authenticated`, `user_not_authenticated`) | Frontend `$lib/auth/middleware.ts` `AUTH_CHALLENGE_CODES` (refresh-and-retry keys on them); `ErrorMessagesTests.AuthChallengeCodes_MatchFrozenWireStrings` |
| **`ErrorMessages.User.LastPlatformOperatorCannotDelete`** / **`ErrorMessages.Admin.LastPlatformOperatorCannotDelete`** / **`ErrorMessages.Roles.PlatformOperatorPermissionsFixed`** / **`ErrorMessages.Admin.LastRoleHolder`** (frozen codes `user_last_superuser_cannot_delete`, `admin_last_superuser_cannot_delete`, `roles_superuser_permissions_fixed`, `admin_last_role_holder`) | `PlatformOperatorGuard` callers (`UserService.DeleteAccountAsync`, `AdminService.DeleteUserAsync`, `AdminService.RemoveRoleAsync`), `RoleManagementService.SetRolePermissionsAsync`; API clients that rely on the shipped wire codes (the frontend does not key on them today); `ErrorMessagesTests.FrozenRenamedCodes` + `PlatformOperatorCodes_MatchFrozenWireStrings` |
| **`RefreshToken`** entity / **`RefreshTokenConfiguration`** (`Used`, `Invalidated`, `ReissueCount` are concurrency tokens) | Every tracked `RefreshToken` update must handle `DbUpdateConcurrencyException` or go through `RefreshTokenRevocationExtensions`; `ExpiredRefreshTokenCleanupJob` filter; migration; `TokenSessionServiceTests` |
| **Data Protection registration** (`AddPersistedDataProtection`, `DataProtectionApplicationName` in `Infrastructure/Features/Authentication/Extensions/ServiceCollectionExtensions.cs`; `DataProtectionKeys` table in `auth`) | Changing the application name or the storage invalidates every outstanding password reset, email verification and invitation link; schema change needs a migration; the `Microsoft.AspNetCore` Serilog override in every `appsettings*.json` must stay above Debug, which is where the key repository logs the unencrypted key XML (the API test only covers the base settings); `DataProtectionRegistrationTests` (Api), `DataProtectionPersistenceTests` (Component); `docs/security.md` (Data Protection & Audit), `docs/before-you-ship.md` |
| **`RefreshTokenRevocationExtensions`** (Infrastructure - concurrency-safe bulk revocation) | `TokenSessionService.RevokeUserTokensAsync`, `AdminService.RevokeUserSessionsAsync` (both must call the shared non-cancellable `RevokeUserSessionsAsync`, which rotates the stamp directly on the DbContext in `finally` with retries, never through `UserManager`), `AuthenticationService` (password change/reset, logout ordering), `TokenSessionServiceTests`, `AdminServiceTests`, `AdminServiceDisableTwoFactorTests` |
| **`SecurityStampRotationExtensions`** (Infrastructure - commits a role change with its holder stamp rotation, runs that rotation, evicts their user and security-stamp cache entries, owns the `NewSecurityStamp` format) | `RoleManagementService.SetRolePermissionsAsync` and the role seeder (scope or grants-all convergence, platform-permission revocation) run their change through `CommitRoleChangeAsync` (one transaction per attempt inside the execution strategy) and call `RotateRoleHolderStampsAsync` inside it, which saves the holders in chunks of 500 in id order, each read right before its save: a concurrent holder change re-reads and re-saves only its chunk (up to 3 saves), so routine holder traffic cannot block a change to a widely held role; any other conflict, or a chunk that keeps conflicting, rolls back and re-stages from fresh rows, up to 3 attempts, then set-permissions fails with `roles_permissions_update_conflict` and the seeder aborts startup naming the role; `EvictUserAuthCachesAsync` only after commit; `RefreshTokenRevocationExtensions` (shares `NewSecurityStamp`); `SecurityStampRotationExtensionsTests`, `SeedRolesTests`, `RoleManagementServiceTests` (all inject the conflict with `ConcurrentUserWriteInterceptor`) |
| **`RefreshTokenOptions.MaxReuseGracePeriod`** | `RefreshTokenOptions.Validate`, `ExpiredRefreshTokenCleanupJob.ExpirationGracePeriod` (must stay above it; `ExpiredRefreshTokenCleanupJobTests`), `appsettings.json` `ReuseGracePeriod` |
| **`Result.cs`** / **`Error.cs`** (Shared - change pattern) | Every service + every controller that matches on `Result`; `ProblemFactory` |
| **`ProblemFactory`** (WebApi - ProblemDetails shape, `code` extension) | `ProblemDetailsSchemaTransformer` (OpenAPI), `ExceptionHandlingMiddleware`, `OriginValidationMiddleware`, `RateLimiterExtensions`, `ProblemDetailsAuthorizationHandler`, `Program.cs` (`EnsureCode`), `ProblemDetailsAssert` + `ProblemDetailsCodeTests` (Api.Tests), frontend `v1.d.ts` regeneration |
| **Application interface** (change signature) | Infrastructure service implementation, controller calling the service |
| **Application DTO** (add/rename/remove field) | Infrastructure service, WebApi mapper, WebApi request/response DTO, frontend types |
| **Infrastructure Options class** | `appsettings.json`, `appsettings.Development.json` (excluded from production publish - see `StripDevConfig`), DI registration |
| **WebApi controller** (change route/method) | Frontend API calls, `v1.d.ts` regeneration |
| **WebApi request DTO** (add/rename/remove property) | Validator, mapper, frontend types, frontend form |
| **WebApi response DTO** (add/rename/remove property) | Mapper, frontend types, frontend component displaying data, `Api.Tests/Contracts/ResponseContracts.cs` |
| **`Program.cs`** (change middleware order) | Test full request pipeline - order matters for auth, CORS, rate limiting; `RequestLogEnrichmentMiddleware` stays right after `UseAuthentication`, ahead of rate limiting and authorization (`RequestLogEnrichmentMiddlewareTests` pins both with a 429 and a 403); `UseSerilogRequestLogging` keeps `options.Logger` set to the configured logger, or the completion event falls back to the console-only bootstrap logger and never reaches OpenTelemetry, and keeps `options.IncludeQueryInRequestPath = false`, because a query string can carry PII such as the admin user search term (`RequestLogEnrichmentMiddlewareTests` scans a search request; its test host sets the raw target as Kestrel does); `ExceptionHandlingMiddleware` stays after `UseSerilogRequestLogging`, or its `IDiagnosticContext.SetException` has no completion event to attach the exception to; `Program` is the only type that writes to the static `Log`, the console-only bootstrap logger (`BootstrapLoggerTests` enforces it across Infrastructure and WebApi), and everything else logs through the configured logger from DI; `docs/multitenancy.md` describes that rule (Tests), and under Operations the console-only log of the exception that stops startup and that every configured-logger event is printed once; `builder.Logging.ClearProviders()` stays ahead of `AddServiceDefaults`, because `writeToProviders: true` hands every configured-logger event to each registered logger provider, so a default console provider prints a second copy, and clearing after `AddServiceDefaults` also removes the OpenTelemetry provider (`LoggerProviderTests` pins the OpenTelemetry provider as the only one besides the test capture, and that an event is exported through it once); `app` stays `await using`, so a startup step that throws before `RunAsync` still disposes the container, which flushes the configured logger and the OpenTelemetry exporter (`DatabaseInitializationLoggingTests`); update `CustomWebApplicationFactory` if new services need mocking |
| **`BaseEntity.cs`** | `BaseEntityConfiguration`, `AuditingInterceptor`, all entities |
| **`FileStorageOptions`** (change S3 storage config) | `appsettings.json`, `MyProject.AppHost/Program.cs` (`.WithEnvironment()`), `appsettings.Testing.json` |
| **`EmailOptions`** (change config shape) | `appsettings.json`, `appsettings.Development.json`, `appsettings.Testing.json`, `ServiceCollectionExtensions` (email DI), `EmailOptionsValidationTests`, `EmailServiceRegistrationTests` |
| **`IEmailService`** (change sending contract) | `NoOpEmailService`, `SmtpEmailService`, `BackgroundEmailService`, `EmailDeliveryJob`, `CustomWebApplicationFactory` |
| **`SmtpEmailService`** (change SMTP delivery) | `EmailDeliveryJob` (job executor), `SmtpEmailServiceTests`, `EmailDeliveryJobTests` |
| **`EmailDeliveryJob`** (change job signature/retry policy) | `BackgroundEmailService` (enqueue expression), `EmailDeliveryJobTests`, `BackgroundEmailServiceTests`, `docs/features.md` |
| **Email DI routing** (`AddEmailServices` - background vs direct vs no-op) | `EmailServiceRegistrationTests`, `docs/before-you-ship.md` |
| **`IEmailTemplateRenderer`** (change rendering contract) | `FluidEmailTemplateRenderer`, `TemplatedEmailSender`, `FluidEmailTemplateRendererTests` |
| **`ITemplatedEmailSender`** (change send-safe contract) | `TemplatedEmailSender`, all services calling `SendSafeAsync()` (`AuthenticationService`, `AdminService`), `TemplatedEmailSenderTests` |
| **`EmailTemplateModels.cs`** (add/rename model record) | Matching `.liquid` templates (variables must match snake_case model properties), `FluidEmailTemplateRenderer.AllowedModelTypes` (add the model type to the allow-list), services that construct the model, `FluidEmailTemplateRendererTests` |
| **`.liquid` email template** (change variable/layout) | Matching model record in `EmailTemplateModels.cs`, `_base.liquid` if layout change, `FluidEmailTemplateRendererTests` |
| **`_base.liquid`** (shared email layout) | All rendered HTML emails, `FluidEmailTemplateRendererTests` layout assertions |
| **`FluidEmailTemplateRenderer`** (change rendering/caching logic) | `FluidEmailTemplateRendererTests`, `AllowListMemberAccessStrategyTests`, `TemplatedEmailSender` |
| **`TemplatedEmailSender`** (change render+send wrapping) | `TemplatedEmailSenderTests`, `AuthenticationService`, `AdminService` |
| **`IFileStorageService`** (change upload/download contract) | `S3FileStorageService`, `UserService` (avatar ops), any future consumer |
| **`IImageProcessingService`** (change avatar processing) | `ImageProcessingService`, `UserService.UploadAvatarAsync` |
| **`ApplicationUser.HasAvatar`** (change avatar flag) | `UserOutput`, `AdminUserOutput`, `UserResponse`, `AdminUserResponse`, `UserMapper`, `AdminMapper`, frontend `v1.d.ts` types, `ProfileHeader.svelte`, `UserNav.svelte` |
| **Avatar endpoints** (`PUT/DELETE/GET`) | `UploadAvatarRequest`, `UploadAvatarRequestValidator`, `UserMapper`, frontend `AvatarDialog.svelte` |
| **`AuditActions.cs`** (add action constant) | Service that logs it, frontend `$lib/utils/audit.ts` (label, variant, and a description when the metadata needs one), i18n keys in `messages/{locale}/audit.json`; `audit.test.ts` parses `AuditActions.cs` and fails when an action has no label or no `audit_action_*` key in the `en` or `cs` file, the only locales it imports (the `frontend` paths filter in `.github/workflows/ci.yml` matches `AuditActions.cs`, so a backend-only change runs it; keep the path in step in both and in `docs/multitenancy.md` (Tests) if the file moves) |
| **`AuditEvent` entity** (change fields) | `AuditEventConfiguration`, `AuditService`, Application DTOs (`AuditEventOutput`), WebApi DTOs, `AuditMapper`, frontend types |
| **`HybridCache`** (caching abstraction - change caching usage) | `NoOpHybridCache`, `UserCacheInvalidationInterceptor`, all services using `HybridCache` (`AdminService`, `AuthenticationService`, `UserService`, `RoleManagementService`), `SecurityStampRotationExtensions` (also used by the role seeder), `CustomWebApplicationFactory` mock |
| **`CacheKeys.cs`** (Application - rename/remove key) | All services referencing the changed key, `SecurityStampRotationExtensions`, `UserCacheInvalidationInterceptor` |
| **`CachingOptions`** (Infrastructure - change config shape) | `appsettings.json`, `appsettings.Development.json` |
| **`ICookieService`** (Application - change cookie contract) | `CookieService`, `AuthenticationService`, `UserService` |
| **`CookieNames`** (Application - rename/remove cookie name) | `AuthController`, `AuthenticationService`, `UserService` |
| **`IUserService`** (Application/Identity - change user service contract) | `UserService`, `UsersController`, `CustomWebApplicationFactory` mock |
| **`IUserContext`** (Application/Identity - change context contract) | `UserContext`, `AuthenticationService`, `UserService`, `AuditingInterceptor`, `UsersController`, `AdminController`, `RequestLogEnrichmentMiddleware` (reads only `UserId`; `LogEnrichmentTests` enforces) |
| **`EmailTemplateNames.cs`** (Application - add/rename template name) | Services constructing `SendSafeAsync()` calls, matching `.liquid` template files |
| **`AppRoles.cs`** (add role, change a rank) | Add a `RoleDefinition` entry to `Definitions` (name, rank, scope, flags, default permissions) - seeding upserts it automatically; ranks are gapped (User 100, Admin 200, Superuser 300) so custom roles can sit between them, and they reach API clients as `rank` in the role responses, so changing one is a value change for consumers (`AppRolesTests`; the frontend reads ranks from the API, but the built-in rank numbers are also stated in: the `Rank` XML docs of `AdminRoleOutput`, `RoleDetailOutput`, `AdminRoleResponse`, `RoleDetailResponse` and `CreateRoleRequest`, which reach the OpenAPI spec, so regenerate `v1.d.ts` after changing them; the `AppRoles` class summary; the hierarchy lines in `.claude/rules/backend.md` and `.claude/skills/security-conventions/SKILL.md`; the `roles.test.ts` fixtures and the `formatBuiltInTenantRoleRanks` doc example in `$lib/utils/roles.ts`; the rank fixtures, asserts and comments in `AppRolesTests`, `RoleAuthorityResolverTests`, `RoleAuthorityParityTests`, `RoleManagementServiceTests`, `SeedRolesTests`, `AdminServiceTests`, `AdminServiceDisableTwoFactorTests`, `AdminControllerTests` and `RoleRankRulesTests` (grep `src/backend/tests` for the old rank values, as this list may not be complete); and `docs/security.md` (Authorization, including the highest tenant rank), `docs/features.md` and `docs/multitenancy.md`); the lowest platform definition rank is the exclusive tenant rank ceiling in `RoleRankRules` (the role API and the seeder's tenant rank abort); startup validation (`ValidateRoleDefinitions`) rejects a negative rank, grants-all on a tenant role, a platform rank at or below a tenant rank, platform default permissions on a tenant role, a non-system platform role and a platform-operator role below the highest rank of all roles (`RoleDefinitionValidationTests`); `RoleManagementService` checks `AppRoles.All` for system role collisions; `AppRolesTests`; a new platform-scope role makes the statements that the Superuser is the only platform role stale in `docs/architecture.md` (Authority and Tenancy), `docs/troubleshooting.md` (Permission changes not taking effect, Which user should I log in as?), `docs/multitenancy.md` (Direction) and `docs/features.md` (Admin Panel API) |
| **`AppPermissions.cs`** (add permission) | Declare it in a nested class carrying `[PermissionScope]` (discovery throws without it; `AppPermissionsTests` pins each class's scope), seed via `DefaultPermissions` in `AppRoles.Definitions` (platform-scope permissions only on platform roles), add `[RequirePermission]` to endpoints, update frontend `$lib/utils/permissions.ts`; moving a permission to platform scope revokes it from every tenant role at the next startup; frontend `routes.test.ts` parses this file (each `[PermissionScope(RoleScope.X)]` class body up to its first closing brace) and fails when an `adminRoutes` page's `scope` differs from its permission's scope, so a scope change moves the page too (the `frontend` paths filter in `.github/workflows/ci.yml` matches `AppPermissions.cs`, so a backend-only change runs it; keep the path in step in both and in `docs/multitenancy.md` (Tests) if the file moves); a new or moved platform-scope class also changes the platform lists in `docs/security.md` (Role and permission scope), `docs/multitenancy.md`, `docs/troubleshooting.md`, `docs/architecture.md`, `docs/features.md` and `docs/before-you-ship.md` |
| **`RoleScope`** / **`PermissionScopeAttribute`** (Application/Identity/Constants - `Tenant = 0` so an unset value fails closed; serialized as `"Tenant"`/`"Platform"`, so renaming a value breaks API clients and stored rows) | `ApplicationRole.Scope` + `ApplicationRoleConfiguration` (string column, `'Tenant'` default for upgraded rows, no check constraint; `ApplicationRoleScopeColumnTests`), the role seeder's startup abort for a stored value that is not exactly one of the names (EF throws reading an unknown name), `RoleDefinition.Scope` in `AppRoles`, `AppPermissions` (`Platform` list, `GetScope`), `RoleAuthorityRules`, `RolePermissionPolicy`, `AdminRoleOutput`/`RoleDetailOutput`/`PermissionGroupOutput` -> `AdminRoleResponse`/`RoleDetailResponse`/`PermissionGroupResponse` (`AdminMapper`) -> `v1.d.ts`, `ResponseContracts`; frontend `RoleScope` alias (`$lib/types`), `isPlatformScope`, `getAssignablePermissionGroups` and `getRolePermissionsToSave` in `$lib/utils/roles.ts` (`roles.test.ts`; compare the exact `'Platform'` value, anything else reads as tenant) used by the Platform badge in `RoleCardGrid` and the role detail page and by `RolePermissionsSection` (hides platform groups for a tenant role and never saves their permissions); the admin navigation sections (`adminRoutes` `scope` and the `adminScopes` order in `$lib/config/routes.ts`, the section label maps in `AppSidebar` and `CommandPalette`; see the `routes.ts` row); the docs listed in the `AppPermissions.cs` row |
| **`RoleAuthorityRules`** (Infrastructure/Identity - the platform-operator predicate: `Platform` scope and `GrantsAllPermissions`, plus its EF expression; never read `GrantsAllPermissions` as authority on its own) | `RoleAuthorityResolver` (`*`), `PlatformOperatorGuard`, `RoleManagementService` (fixed-permissions check, authority rule, `GetRoleDetailAsync` flags and `grantablePermissions`), `RolePermissionPolicy.EffectiveForAuthority` (`*` for an operator role; used by `RoleManagerExtensions.GetEffectivePermissionsAsync` for the mutations and the `AdminService` assign escalation, and by the role list and detail read models through `RoleManageAuthority`), `AdminService.GetRolesAsync` (reported grants-all flag), `ApplicationBuilderExtensions.ValidateRoleDefinitions` (operator definitions carry the highest rank); `RoleAuthorityRulesTests`, `RoleAuthorityParityTests`, `RoleDefinitionValidationTests`; `docs/security.md` (Multitenancy seam) |
| **`RoleRankRules`** (Infrastructure/Identity - the tenant role rank range: at least 0 and below the lowest platform-scope definition rank) | `RoleManagementService` (`FindRankViolation` on create and update, `roles_rank_out_of_range`; `MaxSettableRank` for the role detail's `rankRange` and `GetCallerAuthorityAsync`'s `newRoleRankRange`, `CeilingOrNull` for its `tenantRankCeiling`; both `FindRankViolation` codes stay separate and the read model must agree with them, pinned by `RoleAuthorityParityTests`), the role seeder's `EnsureEveryTenantRoleRankIsValidAsync` startup abort; `ApplicationRole.Rank` + `ApplicationRoleConfiguration` (default 0, column comment states the range; `ApplicationRoleRankColumnTests`); `RoleRankRulesTests`, `RoleManagementServiceTests`, `SeedRolesTests`; client-side rank validation mirrors only the 0 floor and the 32-bit limit (`parseRoleRank` in `$lib/utils/roles.ts`, called through `buildCreateRoleBody` and `buildUpdateRoleBody`, which `CreateRoleDialog` and `RoleDetailsCard` use, covered by `roles.test.ts`; the ceiling and the caller check stay server-side, translated through `roleAuthorityErrorMessages`); the stated range in `docs/security.md` (Authorization, Multitenancy seam) and `docs/multitenancy.md` (What Is in Place, Database and First Start, API Consumers) |
| **`RolePermissionPolicy.Effective`** (Infrastructure/Identity - the single filter from stored role claims to granted permissions: known permissions the role's scope allows) | Every raw role-claim reader: `RoleManagerExtensions.GetGrantedPermissionsAsync`, `AdminService.GetRolesAsync`, `RoleAuthorityResolver.ResolveAsync`; the writer methods that read raw claims on purpose (`RoleManagementService.SetRolePermissionsAsync`, the seeder's `SeedDefaultPermissionsAsync`, `RevokePlatformPermissionsFromTenantRolesAsync` and `PlatformClaimsOnTenantRoles`) are allow-listed per method in `RoleClaimReaderTests` (Architecture, `IlScanner.FindMethodsReferencing`), which fails on any other method that reads raw claims, even in an allow-listed type, and requires each listed reader to call `Effective` itself (`EffectiveForAuthority`, the authority view built on it, does not count); `RolePermissionPolicyTests`; `docs/security.md` (Multitenancy seam) |
| **Role seeder** (`Persistence/Extensions/ApplicationBuilderExtensions.SeedRolesAsync`) | `ValidateRoleDefinitions`; `EnsureEveryRoleScopeIsKnownAsync` aborts startup naming every role whose stored `Scope` is not exactly `'Tenant'` or `'Platform'`, before any role is read or written (`RolesWithUnknownScope` compares the stored text, pinned by `ApplicationRoleScopeColumnTests`); converges `IsSystem`/`Rank`/`Scope`/`GrantsAllPermissions` on system roles (rotates holder stamps only when `Scope` or `GrantsAllPermissions` changes); `EnsureEveryTenantRoleRankIsValidAsync` (after the upserts, so built-in ranks are already converged) aborts startup naming every tenant role whose stored rank is negative or not below the lowest platform rank (`RoleRankRules`); `EnsureNoTenantRoleGrantsAllPermissionsAsync` aborts startup naming the role; `RevokePlatformPermissionsFromTenantRolesAsync` deletes platform claims from tenant roles, rotates holder stamps and writes one `SystemRevokePlatformPermissions` audit event per role in one transaction, evicts caches after commit, logs a Warning with role id and permission names; both stamp-rotating paths commit through `CommitRoleChangeAsync` (a concurrent holder change re-saves only its chunk of holders, any other conflict retries from fresh rows) and abort startup naming the role after the last attempt; new paths use tracked changes so InMemory runs them, and a converged database opens no transaction (`CustomWebApplicationFactory` runs the seeder without ignoring transaction warnings); every database initialization step (migrations, role and user seeding) logs through the configured Serilog logger that `InitializeDatabaseAsync` resolves from DI, never the static `Log`, so its events, the revocation Warning included, reach OpenTelemetry and follow `Serilog:MinimumLevel` (`BootstrapLoggerTests` enforces); user seeding names an entry by its `Seed:Users` index, the `PiiMasker.MaskEmail` form of its email, or both, and never logs the configured password or any raw configured value, because a mis-substituted deploy variable can put the password into any slot; the masked form still keeps the value's first character, the first character after `@` and the text from the domain's last dot, so a password containing `@` that is swapped into the Email slot can leak those parts; `SeedRolesTests`, `RoleDefinitionValidationTests`, `DatabaseInitializationLoggingTests` (events reach the logger providers under the seeder's category; scans every event for the raw seed emails and passwords); the upgrade note in `docs/multitenancy.md` (first-start steps, abort cases, Tests and Operations), and where the revocation is recorded and logged in `docs/security.md` (Role and permission scope) and `docs/troubleshooting.md` (Permission changes not taking effect) |
| **`PiiMasker.cs`** (Shared - change masking rules) | `AdminMapper.WithMaskedPii` extensions, `AuthenticationService` and `AdminService` (masked audit metadata + logs), `PiiMaskerTests` (Unit.Tests), `AdminMapperPiiTests` |
| **`AdminUserQueryExtensions`** (Infrastructure/Features/Admin - admin users list search and order; without `users.view_pii` the search matches only first and last name and the order is last name, first name, id, so neither reveals emails) | `AdminService.GetUsersAsync` (`canViewPii` on `IAdminService`), `AdminController.ListUsers` (derives `canViewPii` once for both the service call and `WithMaskedPii`), the `search` description on `ListUsersRequest` (reaches the OpenAPI spec, so regenerate `v1.d.ts`), the users page search placeholder (`admin_users_searchByNamePlaceholder` when `piiMasked`, en/cs `admin.json`); `AdminUserQueryExtensionsTests`, `AdminControllerTests`, `AdminUserListTests` (Architecture); `docs/security.md` (PII Compliance) |
| **`RequirePermission` attribute** (add to endpoint) | Remove any class-level `[Authorize(Roles)]`; ensure permission is defined in `AppPermissions.cs` |
| **`IRoleAuthorityResolver`** / **`UserAuthority`** (Infrastructure/Identity - role-derived authority seam; joins roles by id, never by name; `*` only for a platform-operator role per `RoleAuthorityRules`, otherwise the union of each role's `RolePermissionPolicy.Effective` set) | `JwtTokenProvider` (role + permission claims, `TenantScope.SingleTenant`), `UserService` (`/users/me` roles + permissions, wildcard expanded to `AppPermissions.All`; the frontend's exact-match `hasPermission` in `$lib/utils/permissions.ts`, and with it the admin layout gate, page guards and `getAdminSections`, depends on this expansion, so never expose `*`), `AdminService.EnforceHierarchyAsync` (ranks, also gates `GetUserAuditTrailAsync`), `PermissionEscalationGuard` (held set), `RoleManageAuthority` (`EvaluateAuthority`/`Evaluate` read rank and the held set; `HoldsRole` by `RoleIds` for `heldByCaller` and the description-only exemption in `UpdateRoleAsync`), `RoleManagementService` (`CheckManageAuthority` maps the `RoleManageAuthority` rule, the read flags in `GetRoleDetailAsync` and the caller's rank, `highestRoles` by role id and `roles.manage` in `GetCallerAuthorityAsync`), `AdminService.GetRolesAsync` (resolves the caller once for the list flags; `AdminServiceTests` pins the call count); `RoleAuthorityResolverTests`, `RoleAuthorityParityTests` (token, `/users/me`, hierarchy, escalation matrix + case-collision), `RoleManagementServiceTests`; `docs/security.md` (Multitenancy seam) and `docs/multitenancy.md`; tenant filtering added here must also reach the direct `UserRoles` readers that show assignments: the roles in `AdminService` user responses and the holder counts in `AdminService.GetRolesAsync` and `RoleManagementService.GetRoleDetailAsync`, and the unverified-holder check of a re-rank in `RoleManagementService.HasUnverifiedHolderAsync` |
| **`IPlatformOperatorGuard`** / **`PlatformOperatorCapture`** (Infrastructure/Identity - platform-operator lockout invariant; shared `RoleAuthorityRules.IsPlatformOperatorRoleExpression` predicate, joins roles by id) | `UserService.DeleteAccountAsync` (capture for user deletion), `AdminService.DeleteUserAsync` (capture for user deletion), `AdminService.RemoveRoleAsync` (capture for role removal); all three capture and call `RecheckAsync` inside their SERIALIZABLE (relational) transaction on every attempt of the retrying execution strategy, resetting the change tracker and reloading the user on retry; registered in `AddUserContext`; `PlatformOperatorGuardTests`, plus lockout tests in `AdminServiceTests` and `UserServiceTests` (wiring); `docs/security.md` (Multitenancy seam) |
| **`TenantScope`** / **`ITenantContext`** (Application/Tenancy - tenant scope seam) | `TenantContext` + `AddTenantContext` (Infrastructure/Tenancy, called from `Program.cs`), request-path resolver callers (`UserService`, `AdminService`, `PermissionEscalationGuard`, `RoleManagementService`), job dispatcher (`ApplicationBuilderExtensions.RunJobAsync` sets `System`); `TenantScopeTests` (Unit), `TenantContextTests` (Component), `TenancyTests` (Architecture); `docs/multitenancy.md` (roadmap) and `docs/architecture.md` (Authority and Tenancy) |
| **`ITenantScopeSetter`** (Infrastructure/Tenancy - internal, not in DI) | Only `TenantContext` and the job dispatcher may depend on it (`TenancyTests` enforces); never inject it into request code |
| **Job dispatcher** (`ApplicationBuilderExtensions.ExecuteJobAsync`) | Keep the public `ExecuteJobAsync(string)` signature (Hangfire persists it; `JobManagementService` references it); scope setup and the `ActorScope` `system` log tag live in `RunJobAsync`; `TenantContextTests`, `JobDispatcherLogEnrichmentTests` |
| **`LogPropertyNames`** / **`ActorScopes`** (Infrastructure/Logging - `UserId` and `ActorScope` log properties; log queries filter on them, so names and values are frozen) | `RequestLogEnrichmentMiddleware` (`user`/`anonymous`), job dispatcher `RunJobAsync` (`system`); `RequestLogEnrichmentMiddlewareTests` (Api.Tests) and `JobDispatcherLogEnrichmentTests` (Component.Tests) pin the literals; a message template names `{UserId}` only for the actor and `{TargetUserId}` for any other user the event is about, and the audit service names its recorded user `{AuditUserId}` (see the `UserId` doc; `LogTemplateTests` pins the methods that name `{UserId}`) |
| **`RequestLogEnrichmentMiddleware`** (WebApi - tags request logs with `UserId` and `ActorScope`) | Sets each property on `IDiagnosticContext` (request-completion event) and on the Serilog `LogContext` (events written in the request's async flow further down the pipeline, which needs `Enrich: FromLogContext` in `appsettings.json`; a HybridCache cache-miss fetch runs outside that flow, so its events are untagged); only the user id, never the email or username (`LogEnrichmentTests` enforces, `RequestLogEnrichmentMiddlewareTests` scans every captured event); registration order in `Program.cs`; `ExceptionHandlingMiddleware` runs upstream, so its error log is untagged, and attaches an unhandled exception to the tagged completion event instead (`RequestLogEnrichmentMiddlewareTests`); a future tenant id is tagged here |
| **`RoleManagementService`** (change role behavior) | Verify system role protection rules and scope rules (custom roles are always `Tenant`; a custom role's rank is set on create and update through `FindRankViolation`: `roles_rank_out_of_range` outside `RoleRankRules`, `roles_rank_insufficient` at or above the caller's rank, rank 0 on create always allowed, `roles_system_role_rank_cannot_be_changed` for a system role, `roles_rank_requires_verified_holders` when raising a role above 0 while a holder's email is unverified, the counterpart of the assignment check in `AdminService.AssignRoleAsync`, which writes the role's concurrency stamp on every assignment of a custom role so a concurrent re-rank and the assignment conflict instead of the re-rank missing an unverified holder or the assignment resting on a stale rank (`AssignRoleReRankRaceTests` runs both orders, for unverified and verified targets, through the real Identity stores); the update audit metadata records `rank`/`previousRank` only when the rank changed, via `BuildUpdateAuditMetadata`; a rank change rotates no stamps because rank is resolved per request; `SetRolePermissionsAsync` rejects a platform permission on a tenant role with `roles_platform_permission_not_assignable` after the authority and known-permission checks, before the escalation guard), check security stamp rotation (`SecurityStampRotationExtensions`, caches evicted after commit), `SetRolePermissionsAsync` commits through `CommitRoleChangeAsync` and answers `roles_permissions_update_conflict` (400, nothing changed, retryable) when the role's holders keep changing; verify frontend role detail page and create dialog (`roleAuthorityErrorMessages` in `$lib/components/admin/role-errors.ts` translates `roles_platform_permission_not_assignable`, `roles_permissions_update_conflict` and the rank codes `roles_rank_out_of_range`, `roles_system_role_rank_cannot_be_changed` and `roles_rank_requires_verified_holders`, en/cs `admin.json`; the rank field in `CreateRoleDialog` and `RoleDetailsCard` is editable per `getRoleEditorState().canEditRank`, its help text (`RoleRankHelp`, shared by both) lists the built-in tenant ranks from the roles list via `formatBuiltInTenantRoleRanks` (the role detail load fetches the roles list for it), and both build their request bodies with `buildCreateRoleBody` and `buildUpdateRoleBody` (`roles.test.ts`), which send no rank when `canEditRank` is false; `RoleManagement.svelte` translates `admin_email_verification_required` on assignment; the rank badge in `RoleCardGrid` and the role detail page); `GET /api/v1/admin/roles/authority` (`GetCallerAuthorityAsync`, see the role read models row); `docs/security.md` (Security stamp validation, Role and permission scope) and `docs/multitenancy.md` (API Consumers) |
| **Role authority rule** (`RoleManageAuthority` in Infrastructure/Identity: `EvaluateAuthority` is the rule the mutations map through `RoleManagementService.CheckManageAuthority`, `Evaluate` the read layer that adds `roles.manage`; rank strictly above + holds every effective role permission; description-only exemption for held roles, never for a rename or re-rank; a new rank must also be below the caller's rank; codes `roles_rank_insufficient` 400, `roles_target_permissions_unheld` 403) | `UpdateRoleAsync`, `DeleteRoleAsync`, `SetRolePermissionsAsync`, `GetRoleDetailAsync` and `AdminService.GetRolesAsync` (`CanManage`/`CanEditDescription`/`HeldByCaller`/`LockReason`/`MissingPermissions` on `RoleDetailOutput` and `AdminRoleOutput` -> `RoleDetailResponse` and `AdminRoleResponse` -> `v1.d.ts`; both flags also require `roles.manage`; only a refused mutation logs, reads never do), `RoleManagerExtensions.GetEffectivePermissionsAsync` (shared with `AdminService` assign escalation; `*` only for a platform-operator role, otherwise the role's effective claims); frontend role detail page (editor flags and notices from `getRoleEditorState` in `$lib/utils/roles.ts`, grants-all display via `getDisplayedRolePermissions`; `roles.test.ts`) + `RoleDetailsCard`/`RolePermissionsSection`/`RoleDeleteSection`, `roleAuthorityErrorMessages` (`$lib/components/admin/role-errors.ts`), en/cs `admin.json`; `RoleManagementServiceTests`, `RoleAuthorityParityTests` (read model against mutation outcome); `docs/security.md` (Multitenancy seam) and `docs/multitenancy.md` (API Consumers) |
| **Role read models** (`GET /api/v1/admin/roles`, `GET /api/v1/admin/roles/{id}` and `GET /api/v1/admin/roles/authority`, all `roles.view`, uncached: per-role `canManage`, `canEditDescription`, `heldByCaller`, `lockReason`, `missingPermissions`; on the detail also `rankRange`, `hasUnverifiedHolders` and `grantablePermissions`; the caller's `rank`, `highestRoles`, `canManageRoles`, `newRoleRankRange` and `tenantRankCeiling`; the list is ordered by rank descending, then name ordinal) | `IAdminService.GetRolesAsync(callerUserId)` and `IRoleManagementService.GetRoleDetailAsync`/`GetCallerAuthorityAsync`, `RoleManageAuthority`, `RoleRankRules.MaxSettableRank`/`CeilingOrNull`, `RolePermissionPolicy.EffectiveForAuthority`; `AdminRoleOutput`, `RoleDetailOutput`, `CallerRoleAuthorityOutput`, `RankRangeOutput`, `RoleReferenceOutput` -> the matching `*Response` (`AdminMapper`) -> `AdminController` -> `v1.d.ts`, `ResponseContracts`; `AdminServiceTests`, `RoleManagementServiceTests`, `RoleAuthorityParityTests` (every flag, range and grantable permission must match what the mutations accept), `AdminControllerTests`; `docs/security.md` (Multitenancy seam) and `docs/multitenancy.md` (API Consumers) |
| **`RoleLockReason`** (Application/Features/Admin/Dtos - serialized by name; `EnumSchemaTransformer` emits a closed enum, so adding a value is a client-affecting change even though clients must treat an unknown value as locked; renaming or removing one breaks clients) | `RoleManageAuthority.Evaluate` (precedence: rank above, rank equal, permissions not held, `roles.manage` not held), `AdminRoleOutput`/`RoleDetailOutput` -> `AdminRoleResponse`/`RoleDetailResponse` (the open-set rule is stated on each property, since enum member docs do not reach the spec; `NullableReferenceDescriptionTransformer` lifts each nullable property's description into the spec) -> `v1.d.ts`; `RoleManagementServiceTests`, `RoleAuthorityParityTests` (each rule reason maps to the mutation's error code; `RolesManageNotHeld` maps to an allowed service mutation behind the endpoint's 403), `AdminControllerTests` (string serialization); `docs/multitenancy.md` (API Consumers) |
| **`AuditAuthorityScopes`** (Application/Features/Audit - values of the `authorityScope` audit metadata key; stored in the database, so existing values are frozen) | Platform audit writers (`JobManagementService`, `ProviderConfigService`); frontend `getAuditDescription` in `$lib/utils/audit.ts` never prints the `authorityScope` key (`audit.test.ts`); `AuditAuthorityScopesTests` (Unit.Tests, pins the frozen value) |
| **`AuditTargetTypes`** (Application/Features/Audit - `TargetEntityType` values; stored in the database, so existing values are frozen) | Every `IAuditService.LogAsync` writer (`AdminService`, `RoleManagementService`) and the role seeder's direct `SystemRevokePlatformPermissions` write; `AuditService.GetUserAuditEventsAsync` matches targets only where type is `User` (admin trail and `/users/me/audit`); `AuditTargetTypesTests` (Unit.Tests, pins the frozen values); the target-type rule in the upgrade note of `docs/multitenancy.md` (Your Own Code) |
| **`IAdminService.GetUserAuditTrailAsync`** (admin audit-trail authorization: 404 unknown/deleted, self allowed, else hierarchy 403) | `AdminController.GetUserAuditTrail`; frontend `AuditTrailCard` (`canView`; any 403 shows the restricted state, with the rank message only for `admin_hierarchy_insufficient` and a no-permission message otherwise; 404 not-found state; any other failed first load shows a load-error state, never the empty one), `canViewUserAuditTrail`, `getAuditTrailRestriction` and `isAuditTrailLoadFailure` in `$lib/utils/roles.ts` (`roles.test.ts`), en/cs `audit.json`, user detail page; `AdminServiceTests`, `AdminControllerTests`; `docs/security.md` (Multitenancy seam) and `docs/multitenancy.md` (API Consumers) |
| **`IJobManagementService`** (Application/Features/Jobs - mutations take the caller id and are audited) | `JobManagementService` (writes `AdminTriggerJob`, `AdminPauseJob`, `AdminResumeJob`, `AdminRemoveJob`, `AdminRestoreJobs` with the caller as actor, no target, `jobId` or `definitionCount` + `success` plus `authorityScope` metadata; written as soon as the change takes effect, before any later step that can fail, so a mutation that throws part-way is still attributed; nothing for a failure before the first change or a no-op success; a restore that fails part-way records the definitions re-registered so far with `success: false`; pause, resume, remove and each restored definition hold `IJobMutationLock` and read the scheduler and the `PausedJobs` row only under it), `JobsController` (passes `IUserContext.AuthenticatedUserId`), `CustomWebApplicationFactory` mock; `JobManagementServiceTests`, `JobsControllerTests`; frontend job labels and descriptions in `$lib/utils/audit.ts` |
| **`IJobMutationLock`** / **`JobMutationLock`** (Infrastructure/Features/Jobs - per-job lock: process-local stripe, then a PostgreSQL `pg_advisory_xact_lock` on its own connection, never the caller's `DbContext`, so audit writes are not rolled back) | `JobManagementService` (every job mutation except trigger), `ApplicationBuilderExtensions.RestorePauseStateAsync` (startup applies each paused job under its lock, re-reading the row), `AddJobScheduling` (singleton with the database connection string); `JobMutationLockTests` (the advisory layer runs only with `TEST_POSTGRES_CONNECTION_STRING` set, via `PostgresFactAttribute`), the overlapping-mutation tests in `JobManagementServiceTests`, `JobPauseStateRestoreTests` |
| **`IRecurringJobDefinition`** (add new job) | Register in `ServiceCollectionExtensions.AddJobScheduling()`, job auto-discovered at startup |
| **Job scheduling config** (`ServiceCollectionExtensions.AddJobScheduling`) | `Program.cs` must call `AddJobScheduling()` and `UseJobScheduling()` |
| **`JobSchedulingOptions`** (change `Enabled` semantics) | Email DI (`AddEmailServices` reads `JobScheduling:Enabled` to pick `BackgroundEmailService`), `EmailServiceRegistrationTests` |
| **`RateLimitPolicies.cs`** (add/rename constant) | `RateLimiterExtensions.cs` policy registration, `RateLimitingOptions.cs` config class, `appsettings.json` section, `[EnableRateLimiting]` attribute on controllers |
| **`RateLimitingOptions.cs`** (add/rename option class) | `RateLimiterExtensions.cs`, `appsettings.json`, `appsettings.Development.json` |
| **`RateLimiterExtensions.cs`** (add policy) | Requires matching constant in `RateLimitPolicies.cs` and config in `RateLimitingOptions.cs` |
| **`HostingOptions.cs`** (change hosting config shape) | `HostingExtensions.cs`, `appsettings.json`, `appsettings.Development.json` |
| **`Dockerfile`** (backend - change build/publish steps) | `.dockerignore`, verify published files don't include dev/test config |
| **`Dockerfile`** (frontend - change build steps) | `.dockerignore`, `.npmrc` (copied into image for install-affecting settings), `docker.yml` build args. New `PUBLIC_*` SvelteKit env vars need `ARG`+`ENV` in Dockerfile (before `pnpm run build`), `--build-arg` in `docker.yml`. For runtime env vars, prefer `$env/dynamic/private` with SSR layout data |
| **`MyProject.WebApi.csproj`** (add appsettings file) | If non-production: add `CopyToPublishDirectory="Never"` and matching `rm -f` in `Dockerfile` |
| **`HealthCheckExtensions.cs`** (change endpoints/checks) | Frontend health proxy `+server.ts`, Dockerfile healthcheck command |
| **New infrastructure dependency** (DB, cache, storage, etc.) | `MyProject.AppHost/Program.cs` (add resource + `.WithReference()`/`.WithEnvironment()`) |
| **Connection string config** (change format/name) | Verify `MyProject.AppHost/Program.cs` environment variable mapping still works |
| **`MyProject.ServiceDefaults/Extensions.cs`** | All projects referencing ServiceDefaults, `Program.cs` `AddServiceDefaults()` call |
| **`MyProject.AppHost/Program.cs`** | Verify resource names match `ConnectionStrings:*` and `WithEnvironment` keys match `appsettings.json` option paths |
| **`ProblemDetailsAuthorizationHandler`** | `ProblemFactory.CreateProblemDetails`, `ErrorMessages.Auth` entries, `Program.cs` registration |
| **`CaptchaOptions`** (Infrastructure - Captcha config) | `appsettings.json`, `appsettings.Development.json`, `appsettings.Testing.json`, `TurnstileCaptchaService`, `ServiceCollectionExtensions` |
| **`TurnstileCaptchaService`** (Infrastructure - Captcha service) | `ICaptchaService` interface, `CaptchaOptions`, `AuthController` captcha gate |
| **`TurnstileWidget.svelte`** (Frontend - Captcha widget) | `RegisterForm.svelte`, `ForgotPasswordForm.svelte`, `app.d.ts` (`Window.turnstile`), `TURNSTILE_SITE_KEY` env var (runtime-configurable via `$env/dynamic/private` and SSR layout data) |

### Frontend Changes

| When you change... | Also update... |
|---|---|
| **`$lib/utils/permissions.ts`** (add permission, change `hasPermission`) | Backend `AppPermissions.cs` must have matching constant; update components checking that permission; `hasPermission` is an exact match with no `*` fallback, so it relies on `/users/me` expanding the platform operator role (Platform scope plus grants-all, today Superuser) to `AppPermissions.All` (`UserService.ToPublicPermissions`, pinned by `RoleAuthorityParityTests.CurrentUser_Permissions_MatchBaseline`) |
| **`$lib/utils/form-draft.ts`** (`createFormDraft` - sessionStorage drafts with TTL and field allow-list; `removeLegacyFormDrafts` - removes old localStorage draft keys unread) | `$lib/components/auth/register-draft.ts` (`registerFormDraft`: names only, 30-minute TTL); `RegisterForm.svelte` (the load in `onMount` must run before the save `$effect`); root `routes/+layout.svelte` (removes the legacy `register-form-draft` localStorage key on every app start, drop that call a few releases after #624; calls `registerFormDraft.load()` so an expired draft is purged on every app start); load and save schedule removal of a live draft when its TTL ends, so expiry does not depend on the form being opened again; never add email, phone, password or other secrets to a draft's `fields`; browser tab restore can bring sessionStorage back, so the TTL is the only real limit; `form-draft.test.ts` |
| **`v1.d.ts`** (regenerated) | Type aliases in `$lib/types/index.ts`, any component using changed schemas |
| **`$lib/api/client.ts`** | Every component using `browserClient` or `createApiClient` |
| **`$lib/api/error-handling.ts`** | Components that call `getErrorMessage`, `getErrorCode`, `mapFieldErrors`, `isValidationProblemDetails`, `isRateLimited`, `getRetryAfterSeconds`; `mutation.ts` (wraps these utilities); `ErrorMessagesByCode` maps: OAuth callback page, `LoginForm`, the inline map in `RoleManagement.svelte` (translates `admin_email_verification_required` from `AdminService.AssignRoleAsync`), and `roleAuthorityErrorMessages` (`$lib/components/admin/role-errors.ts`, passed as `messagesByCode` by `CreateRoleDialog`, `RoleDetailsCard`, `RolePermissionsSection`, `RoleDeleteSection`) |
| **`$lib/api/mutation.ts`** | All form components using `handleMutationError()` for rate-limit, validation, and generic error handling |
| **`$lib/state/cooldown.svelte.ts`** | Components that call `createCooldown` for rate limit button disable |
| **`$lib/config/server.ts`** | Server load functions that import `SERVER_CONFIG` |
| **`$lib/config/i18n.ts`** | `LanguageSelector`, root layout |
| **`$lib/config/routes.ts`** (`adminRoutes`: path, permission, `scope`) | `adminPageNav` label + icon in `$lib/components/layout/admin-nav.ts` (type-enforced), the page's `+page.server.ts` guard, `ContentHeader.svelte` segment label + href, `routes.test.ts`; `getAdminSections` drives the `AppSidebar` and `CommandPalette` sections (`'Tenant'` = Administration, `'Platform'` = Platform, typed as `RoleScope`; `routes.test.ts` checks each page's `scope` against its permission's `[PermissionScope]` in `AppPermissions.cs`; a new `RoleScope` value needs a place in the `adminScopes` section order, which the compiler does not check for completeness, and `nav_*` and `commandPalette_*` labels in en/cs `admin.json`); the dashboard `QuickActions` Administration and Platform cards (each linking to `getAdminSectionLanding`, the first page of its section the user may open) and the `WelcomeGuide` Administration entry; the admin layout gate reads every registry permission |
| **`hooks.server.ts`** | All server responses (security headers, locale) |
| **`svelte.config.js`** (CSP) | Test that scripts/styles/images still load; Turnstile needs `script-src` + `frame-src` for `challenges.cloudflare.com` |
| **`+layout.svelte`** (root) | OG/Twitter meta defaults, canonical URL, global title/description - all pages inherit these |
| **`robots.txt/+server.ts`** | Disallow rules for route groups - update when adding new protected route groups |
| **`sitemap.xml/+server.ts`** | Public routes list - update `publicRoutes` array when adding public (non-auth) pages |
| **`app.html`** | FOUC prevention, nonce attribute, theme init |
| **`UserManagementCard.svelte`** | Thin shell - delegates to `RoleManagement.svelte` and `AccountActions.svelte` |
| **i18n keys** (rename/remove) | Same key in all other locale directories, all `m.{key}()` usages |
| **i18n keys** (add) | Add to the correct feature file in all locale directories |
| **Layout components** (Sidebar, Header, ContentHeader) | All pages that use the app shell |
| **`ui/sidebar`** (shadcn, with commented project divergences: touch-sized menu rows on a coarse pointer and in the mobile sheet, wider icon rail on a coarse pointer, safe-area inset padding added to the icon rail width, scrollable collapsed content with a bottom fade cue and matching scroll padding) | `AppSidebar.svelte` (the only menu and content consumer; `Header`, `ContentHeader` and the `(app)` layout use the trigger, provider and inset), `sidebar.test.ts` (class contracts); re-apply the divergences after regenerating the component with the shadcn CLI |
| **`AppSidebar.svelte`** | Navigation links for all pages; admin entries are grouped into Administration and Platform by `getAdminSections` (per-permission gated, empty sections hidden), labels and icons from `admin-nav.ts`; search trigger opens command palette |
| **`ContentHeader.svelte`** | Breadcrumb route-to-label mapping; segment labels must match the sidebar nav items (for admin pages, `adminPageNav` in `admin-nav.ts`: ContentHeader keeps its own copy of those labels and hrefs); detail pages set `dynamicLabel` via `$lib/state/breadcrumb.svelte` |
| **`CommandPalette.svelte`** | Command palette navigation and actions; admin groups come from `getAdminSections` and `admin-nav.ts` like `AppSidebar.svelte` (non-admin nav items must stay in sync with it by hand) |
| **Admin `+page.server.ts`** (add permission guard) | Must check specific permission and redirect if missing |
| **Route `+layout.server.ts`** | All child routes that depend on parent data |
| **Styles (`themes.css`)** | `tailwind.css` mappings, components using the variables |
| **Styles (`tailwind.css`)** | Components using custom Tailwind tokens |
| **`components.json`** (shadcn config) | Future `pnpm dlx shadcn-svelte@latest add` commands |
| **`project.inlang/settings.json`** (`modules`: inlang plugins) | `package.json` + `pnpm-lock.yaml` (each plugin is a devDependency loaded from `./node_modules/`, never a URL), `src/inlang-settings.test.ts`, `docs/troubleshooting.md` (`m.xxx is not a function`) |
| **`.npmrc`** (pnpm settings) | `Dockerfile`, `Dockerfile.local` (both COPY it), CI `--frozen-lockfile` behavior |
| **`src/test-setup.ts`** | All test files (provides global `$app/*` mocks; changes here affect every test) |
| **`src/test-utils.ts`** (shared test utilities) | All route-level test files that import `MOCK_USER`, `createMockLoadEvent`, `createMockCookies` |
| **`$lib/utils/jobs.ts`** (job formatting) | `JobTable.svelte`, `JobInfoCard.svelte`, `JobExecutionHistory.svelte` |

### Cross-Stack Changes

| When you change... | Also update... |
|---|---|
| **Backend endpoint route** | Frontend API calls + regenerate types |
| **Backend response shape** | Regenerate types → update frontend components |
| **Backend auth/cookie behavior** | Frontend `$lib/auth/middleware.ts` (refresh logic), `$lib/auth/auth.ts` |
| **`appsettings.Development.json`** (add dev config override) | Keep standalone defaults (ConnectionStrings, FileStorage, JWT key) in sync with `MyProject.AppHost/appsettings.json` parameters |
| **`.env.example`** (frontend) | `src/frontend/.env.test` if new `PUBLIC_*` var added; `MyProject.AppHost/Program.cs` if a var is also injected by Aspire (`API_URL`, `TURNSTILE_SITE_KEY` test key in run mode) |
| **`.env.test`** (frontend) | `ci.yml` loads it via `cp .env.test .env`; keep in sync with `.env.example` vars |
| **`MyProject.AppHost/Program.cs`** (add env var or parameter) | Verify `appsettings.Development.json` standalone defaults match; frontend env vars (`API_URL`, run-mode `TURNSTILE_SITE_KEY` test key) override `src/frontend/.env*` files, so keep `.env.example` in sync |
| **CORS config** (`CorsExtensions.cs`) | Frontend dev server origin, `ALLOWED_ORIGINS` env var |
| **Rate limiting config** | Frontend may need retry/backoff logic |
| **`appsettings.json`** structure | Options class, `MyProject.AppHost/Program.cs` |
| **CI workflows** (`.github/workflows/`) | Verify `dorny/paths-filter` patterns match project structure |

---

## Key Files Quick Reference

Files that are frequently referenced in impact tables above. For anything not listed here, use Glob/Grep - the codebase follows predictable naming patterns documented in `.claude/rules/`.

### Backend Naming Patterns

```
src/backend/MyProject.{Layer}/
  Shared:          Result.cs, Error.cs, ErrorType.cs, ErrorMessages.cs, PhoneNumberHelper.cs, PiiMasker.cs
  Domain:          Entities/{Entity}.cs
  Application:     Features/{Feature}/I{Feature}Service.cs
                   Features/{Feature}/Dtos/{Operation}Input.cs, {Entity}Output.cs
                   Features/{Feature}/Persistence/I{Feature}Repository.cs
                   Features/Email/EmailTemplateNames.cs
                   Identity/IUserService.cs, IUserContext.cs
                   Identity/Constants/AppRoles.cs, AppPermissions.cs, RoleScope.cs
                   Tenancy/TenantScope.cs, TenantScopeKind.cs, ITenantContext.cs
                   Caching/Constants/CacheKeys.cs
                   Cookies/ICookieService.cs, Constants/CookieNames.cs
                   Persistence/IBaseEntityRepository.cs
  Infrastructure:  Features/{Feature}/Services/{Feature}Service.cs
                   Features/{Feature}/Configurations/{Entity}Configuration.cs
                   Features/{Feature}/Extensions/ServiceCollectionExtensions.cs
                   Persistence/MyProjectDbContext.cs
  WebApi:          Features/{Feature}/{Feature}Controller.cs
                   Features/{Feature}/{Feature}Mapper.cs
                   Features/{Feature}/Dtos/{Operation}/{Operation}Request.cs
                   Features/{Feature}/Dtos/{Operation}/{Operation}RequestValidator.cs
                   Authorization/RequirePermissionAttribute.cs (+ handler, provider, requirement)
                   Authorization/ProblemDetailsAuthorizationHandler.cs
                   Routing/{Name}RouteConstraint.cs
                   Shared/RateLimitPolicies.cs, ProblemFactory.cs
                   Features/OpenApi/Transformers/{Name}SchemaTransformer.cs
                   Program.cs
```

### Frontend Naming Patterns

```
src/frontend/src/
  lib/api/          client.ts, error-handling.ts, mutation.ts, backend-monitor.ts, v1.d.ts (generated)
  lib/components/   {feature}/{Name}.svelte + index.ts (barrel)
  lib/components/ui/{component}/  (shadcn - generated)
  lib/state/        {feature}.svelte.ts
  lib/types/        index.ts (type aliases)
  lib/utils/        ui.ts (cn()), permissions.ts, audit.ts, platform.ts, roles.ts, jobs.ts, form-draft.ts
  messages/         {locale}/*.json (core, dashboard, auth, admin, jobs, audit, 2fa, oauth, avatars)
  routes/(app)/     {feature}/+page.svelte, +page.server.ts
  routes/(public)/  login/+page.svelte
  styles/           themes.css, tailwind.css, animations.css
```

### Job Scheduling Patterns

```
src/backend/MyProject.Infrastructure/Features/Jobs/
  IRecurringJobDefinition.cs                          Interface for recurring jobs
  RecurringJobs/{JobName}Job.cs                       Recurring job implementations
  Examples/ExampleFireAndForgetJob.cs                 Example one-time job (removable)
src/backend/MyProject.Infrastructure/Features/Email/Jobs/
  EmailDeliveryJob.cs                                 Real one-time job: retrying SMTP delivery
  Models/PausedJob.cs                                 Persisted pause state entity
  Configurations/PausedJobConfiguration.cs            EF config → hangfire.pausedjobs
  Services/JobManagementService.cs                    Admin API service (DB-backed pause)
  Services/IJobMutationLock.cs, JobMutationLock.cs    Per-job lock across instances (advisory lock)
  Options/JobSchedulingOptions.cs                     Configuration (Enabled, WorkerCount)
  Extensions/ServiceCollectionExtensions.cs           DI registration
  Extensions/ApplicationBuilderExtensions.cs          Middleware + job registration + pause restore
src/backend/MyProject.Application/Features/Jobs/
  IJobManagementService.cs                            Admin API interface
  Dtos/RecurringJobOutput.cs, ...                     Job DTOs
src/backend/MyProject.WebApi/Features/Admin/
  JobsController.cs                                   Admin job endpoints
  JobsMapper.cs                                       DTO mapping
  Dtos/Jobs/                                          Response DTOs
```

### Email Template Patterns

```
src/backend/MyProject.Application/Features/Email/
  IEmailTemplateRenderer.cs                         Rendering interface (Render<TModel>)
  ITemplatedEmailSender.cs                          Safe render+send interface (SendSafeAsync)
  Models/EmailTemplateModels.cs                     Model records (one per template)
  EmailTemplateNames.cs                             Template name constants (kebab-case)
  IEmailService.cs                                  Sending interface
  EmailMessage.cs                                   Message envelope DTO
src/backend/MyProject.Infrastructure/Features/Email/
  Services/FluidEmailTemplateRenderer.cs            Fluid-based renderer (singleton, cached)
  Services/AllowListMemberAccessStrategy.cs         Restricts template member access to the email model types
  Services/TemplatedEmailSender.cs                  Render+send wrapper (swallows failures)
  Services/BackgroundEmailService.cs                Queues EmailDeliveryJob (Enabled + JobScheduling:Enabled)
  Services/SmtpEmailService.cs                      MailKit SMTP sender (direct when jobs disabled; job executor otherwise)
  Services/NoOpEmailService.cs                      Dev/test no-op sender (when disabled)
  Jobs/EmailDeliveryJob.cs                          Hangfire job: SMTP send with [AutomaticRetry] backoff
  Templates/_base.liquid                            Shared HTML email layout (header, card, footer)
  Templates/{name}.liquid                           HTML body fragment
  Templates/{name}.text.liquid                      Plain text variant (optional)
  Templates/{name}.subject.liquid                   Subject line
  Options/EmailOptions.cs                           FromName, FrontendBaseUrl config
  Extensions/ServiceCollectionExtensions.cs         DI registration (AddEmailServices)
```

### Test Naming Patterns

```
src/backend/tests/
  MyProject.Unit.Tests/
    {Layer}/{ClassUnderTest}Tests.cs             Unit tests (pure logic)
  MyProject.Component.Tests/
    Fixtures/TestDbContextFactory.cs             InMemory DbContext factory
    Fixtures/IdentityMockHelpers.cs              UserManager/RoleManager mock setup
    Services/{Service}Tests.cs                   Service tests (mocked deps)
  MyProject.Api.Tests/
    Fixtures/CustomWebApplicationFactory.cs      WebApplicationFactory config
    Fixtures/TestAuthHandler.cs                  Fake auth handler
    Fixtures/ProblemDetailsAssert.cs             Shared ProblemDetails (status/detail/code) assertions
    Fixtures/LogCaptureWebApplicationFactory.cs  Test host that captures every log event (CapturingLoggerProvider) and every record the OpenTelemetry provider exports (ExportedLogRecorder), raw request target set as Kestrel does
    Shared/ProblemFactoryTests.cs                ProblemFactory + code fallback tests
    Middlewares/ProblemDetailsCodeTests.cs       End-to-end `code` presence across the pipeline
    Contracts/ResponseContracts.cs               Frozen response shapes for contract testing
    Controllers/{Controller}Tests.cs             HTTP integration tests
    Validators/{Validator}Tests.cs               FluentValidation tests
  MyProject.Architecture.Tests/
    DependencyTests.cs                           Layer dependency rules
    NamingConventionTests.cs                     Class naming enforcement
    AccessModifierTests.cs                       Visibility rules
```

### Singleton Files (no pattern - memorize these)

| File | Why it matters |
|---|---|
| `src/backend/MyProject.WebApi/Program.cs` | DI wiring, middleware pipeline |
| `src/backend/MyProject.Infrastructure/Persistence/MyProjectDbContext.cs` | DbSets, migrations, Data Protection key ring (`IDataProtectionKeyContext`) |
| `src/backend/MyProject.Shared/ErrorMessages.cs` | All client-facing errors (`Error` = stable snake_case code + message) |
| `src/backend/MyProject.Application/Identity/Constants/AppRoles.cs` | Declarative role definitions (`RoleDefinition`: rank, scope, flags, default permissions; validated at startup) |
| `src/backend/MyProject.Application/Identity/PermissionEvaluator.cs` | Single permission-check decision point (wildcard-aware); `HasPermission` consumed by `PermissionAuthorizationHandler` and `UserContext`, `HoldsAll` by `PermissionEscalationGuard` and `RoleManagementService` |
| `src/backend/MyProject.Application/Identity/Constants/AppPermissions.cs` | Permission definitions (reflection-discovered; every nested class declares its `[PermissionScope]`) |
| `src/backend/MyProject.Application/Caching/Constants/CacheKeys.cs` | Cache key constants (used across services) |
| `src/backend/MyProject.Application/Features/Email/EmailTemplateNames.cs` | Email template name constants |
| `src/frontend/src/lib/utils/permissions.ts` | Frontend permission constants + helpers |
| `src/backend/MyProject.WebApi/Shared/RateLimitPolicies.cs` | Rate limit policy name constants |
| `src/backend/Directory.Packages.props` | NuGet versions (never in .csproj) |
| `src/frontend/src/lib/components/layout/AppSidebar.svelte` | Navigation entries + command palette trigger |
| `src/frontend/src/lib/components/layout/ContentHeader.svelte` | Desktop breadcrumb header + sidebar toggle (keep route labels in sync with AppSidebar and `admin-nav.ts`) |
| `src/frontend/src/lib/components/layout/CommandPalette.svelte` | Command palette entries (admin groups shared with AppSidebar through `getAdminSections` + `admin-nav.ts`; keep the other entries in sync with AppSidebar) |
| `src/frontend/src/lib/api/v1.d.ts` | Generated types (never hand-edit) |
| `src/frontend/.env.test` | CI + test environment defaults (loaded by `ci.yml`) |
| `src/backend/MyProject.WebApi/appsettings.Testing.json` | Test environment config (disables Hangfire, caching, CORS) |
| `src/backend/tests/MyProject.Api.Tests/Fixtures/CustomWebApplicationFactory.cs` | Test host configuration for API tests |
| `src/backend/MyProject.ServiceDefaults/Extensions.cs` | Aspire shared: OTEL, service discovery, HTTP resilience defaults |
| `src/backend/MyProject.AppHost/Program.cs` | Aspire orchestrator: local dev (PostgreSQL, RustFS, MailPit, API, Frontend) |
