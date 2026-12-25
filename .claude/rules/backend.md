---
paths:
  - "src/backend/**"
---

# Backend rules

Extends the CLAUDE.md hard rules. Copy the nearest feature (roles: `AdminController.CreateRole`, `Dtos/CreateRole/`, `RoleManagementService`).

## Couplings outside src/backend

- DTO, route or status-code change: regenerate `src/frontend/src/lib/api/v1.d.ts` with `/gen-types` (`.claude/skills/gen-types/SKILL.md`).
- New `AuditActions` constant: label and variant in `src/frontend/src/lib/utils/audit.ts` plus `audit_action_*` keys in every locale (`audit.test.ts` parses `AuditActions.cs` and fails without them).
- New `AppPermissions` constant: `src/frontend/src/lib/utils/permissions.ts`, `DefaultPermissions` in `AppRoles.Definitions` if a built-in role gets it, the scope pin in `Unit.Tests/Application/AppPermissionsTests.cs`, and for an admin page the `adminRoutes` scope (`routes.test.ts`). Procedure: `/add-permission` (`.claude/skills/add-permission/SKILL.md`).
- New `.csproj` referenced by WebApi: add its COPY line to the restore layer of `src/backend/MyProject.WebApi/Dockerfile`.
- New `[Required]` options section: values in `appsettings.Testing.json` too, or the API test host fails to start. New rate-limit policy: add it there too (every policy is `PermitLimit` 10000), or API tests fall back to the strict defaults. Options classes: /add-env-var (`.claude/skills/add-env-var/SKILL.md`).

## Style

- `src/backend/.editorconfig` is the enforced source of C# style; do not restate its rules elsewhere. `error` fails the build, `warning` fails `dotnet format --verify-no-changes` (verification and CI).
- Never enable using sorting there: init renames `MyProject`, which changes the order in every derived project. `**/Migrations/` is marked generated and is never formatted.

## Controllers and OpenAPI

- Product endpoints extend `ApiController` (`[Authorize]`, `api/v1/[controller]`). `api/auth/*` and `api/users` are platform routes and stay unversioned on purpose - never move them under `/api/v1` or report them as inconsistent. Public endpoints use `ControllerBase`.
- Success: `Ok(response)`; a create returns `Created(Url.Action(nameof(GetX), new { id }), new CreatedResponse { Id = id })` (root-relative) when the resource has a read endpoint, otherwise 201 with no Location (`StatusCode(StatusCodes.Status201Created, response)`). Never `CreatedAtAction` (its absolute URL leaks the internal host behind the proxy). Never `Created(string.Empty, ...)` (sends an empty Location). A success without a body is `NoContent()` (204), never a bodiless `Ok()` (`OpenApiSpecTests` fails on a 2xx other than 201 or 204 without content). Failures: `ProblemFactory.Create(result.Error, result.ErrorType)`, never `NotFound()`/`BadRequest()`.
- `operationId` is `{ControllerName}_{ActionName}` (`OperationIdOperationTransformer`), a public contract for generated clients: renaming a controller or action changes it, so keep the old id with `[EndpointName]`. Every action needs a `/// <summary>` of one sentence, at most 80 chars, on one line (Scalar titles operations by it and `v1.d.ts` opens its JSDoc with it); authority rules, ordering, caching, cookie and enumeration notes go in `/// <remarks>`, which becomes the operation `description`. `OpenApiSpecTests` enforces the summary shape and that ids stay unique.
- `ResponsePropertiesRequiredSchemaTransformer` marks every non-nullable property of a WebApi `*Response` class `required`, so generated clients see it as always present. Response DTOs are named `*Response`, a value that can be absent is `T?` (never an omitted property), and a conditional `[JsonIgnore]` on any `*Response` property, nullable or not, or a non-`Never` `DefaultIgnoreCondition` is breaking (`OpenApiSpecTests` fails).
- `NullableReferenceDescriptionTransformer` lifts a nullable enum or class property's description (`oneOf: [null, $ref]`) onto the property, where client generators read it.
- `[ProducesResponseType]` per status code; error codes (400/401/403/404) without `typeof(...)`. Each declared status gets a one-line `/// <response code="N">` (the XML generator never adds a status, and an undocumented one shows its reason phrase, which `OpenApiSpecTests` fails); every 400/401/403/404 tag lists the action's `code` values in parentheses, traced through the service (`OpenApiSpecTests` fails on a 4xx naming no code or an unknown one), and pipeline responses keep the fixed wording (`If validation fails (validation_failed)`, `If the user is not authenticated (auth_not_authenticated)`, `If the user does not have the required permission (auth_insufficient_permissions)`).
- Never declare 429 or the cross-origin 403 by hand: `PipelineResponsesOperationTransformer` adds 429 (`server_too_many_requests`, Retry-After) to every operation without `[DisableRateLimiting]` (the global limiter covers them all, an `[EnableRateLimiting]` policy only tightens it) and 403 (`security_cross_origin_request_blocked`, `OriginValidationMiddleware`) to every POST, PUT, PATCH and DELETE, appending its clause to a hand-written 403. It runs after the XML comment transformer and reads no configuration. `CancellationToken` last, and never `/// <param name="cancellationToken">` (it leaks into `requestBody.description`).
- Validators sit next to the request DTO and are auto-discovered. Shared regexes go in `WebApi/Shared/ValidationConstants.cs`. Password asymmetry is deliberate: new passwords get the full policy (`MinimumLength(6)`, lower, upper, digit); existing passwords (current, delete-account, 2FA disable) only `NotEmpty()` + `MaximumLength(255)`. See `ChangePasswordRequestValidator`.

## Errors

- Client errors are only `ErrorMessages.*` entries (`Shared/ErrorMessages.cs`); runtime values go to `ILogger`, never into `Result.Failure()`.
- New `ErrorMessages` entry: map its code in `src/frontend/src/lib/api/error-messages.ts` to a message in every locale (`error-messages.test.ts` parses `ErrorMessages.cs` and fails without it).
- Code = `{nested_class}_{field_name}` snake_case (`ErrorMessagesTests` enforces pattern and uniqueness). Codes are a public contract: adding is additive, renaming or removing is breaking. When renaming a constant keep the old wire code in `FrozenRenamedCodes` and note "wire code frozen for API compatibility" in its XML doc.
- Every ProblemDetails carries `code`: `ProblemFactory` for controllers and middleware, `ProblemFactory.EnsureCode` in `AddProblemDetails` for framework bodies (`validation_failed`, else the snake_case reason phrase such as `not_found`). `ProblemDetailsSchemaTransformer` documents it.
- The caller's own account vanishing mid-session (session user id, held 2FA challenge or OAuth link state) is `auth_user_not_found` with `ErrorType.Unauthorized` (401) on every endpoint, never 400 or 404.
- Identity errors: log the `IdentityError.Code` values, never `.Description` (it can embed emails and enables enumeration), and return a static `ErrorMessages` entry. Register, change-password and reset-password are no exception; client validators give the password-policy feedback. `IdentityErrorDescriptionTests` fails on any production read of `.Description`.

## Authorization

- `[RequirePermission(AppPermissions.X.Y)]` on actions, never class-level `[Authorize(Roles)]`. Every `AppPermissions` class declares `[PermissionScope]` (no default, discovery throws); a platform-scope permission is never granted to, or effective on, a tenant-scope role.
- Authority flows only through `PermissionEvaluator` (`[RequirePermission]`, `IUserContext.HasPermission`), `IRoleAuthorityResolver`, the guards (`PermissionEscalationGuard`, `IPlatformOperatorGuard`) and the pure rules (`RoleManageAuthority`, `UserAssignmentAuthority`, `RolePlacementCalculator`), whose read layers feed the read models. Never branch on a role name, never add an operator bypass in a service. `RoleAuthorityRules.IsPlatformOperatorRole` is the only operator test; `GrantsAllPermissions` alone grants nothing.
- Stored role claims are read for authority or API output only through `RolePermissionPolicy.Effective`. Pure writers (replace, add, revoke) read raw. `RoleClaimReaderTests` fails on unlisted raw access: readers go in `FilteringReaders`, writers in `Writers`.
- Ranks: Superuser 300 > Admin 200 > User 100 (`AppRoles.Definitions`); custom roles default 0 and may sit in [0, lowest platform rank) (`RoleRankRules`, startup abort otherwise). Checks read stored `ApplicationRole.Rank`, never a name. Nobody manages users or assigns/removes roles at or above their own rank, or changes their own roles, locks or deletes themselves.
- User and role-assignment rank and escalation rules live in `UserAssignmentAuthority`: `AdminService` mutations use its inner layer, `GET /api/v1/admin/users/{id}/role-assignment` its read layer, so `canAssign`/`canRemove` never disagree with the mutation. Self-action checks stay in `AdminService`.
- Role update, delete and set-permissions need rank strictly above the role's **and** holding every permission it effectively grants (protects rank-0 roles). Errors `roles_rank_insufficient` (400) and `roles_target_permissions_unheld` (403), checked after the system-role and fixed-permission rules and before name, user-count and permission validation. A description-only edit of a role the caller holds is exempt. Setting a custom role's rank needs it below the caller's (`roles_rank_insufficient`) and in range (`roles_rank_out_of_range`); system ranks are fixed (`roles_system_role_rank_cannot_be_changed`); raising above 0 fails while a holder is unverified (`roles_rank_requires_verified_holders`). `AdminService.AssignRoleAsync` writes the role's concurrency stamp on every custom-role assignment so assignment and re-rank cannot race.
- The rule lives once in `RoleManageAuthority` (Infrastructure/Identity, pure, never logs): mutations map `EvaluateAuthority` to the codes above; role list and detail report `Evaluate` (`canManage`, `canEditDescription`, `heldByCaller`, `lockReason`, `missingPermissions`; both flags also need `roles.manage`). Read models never re-derive it; `RoleAuthorityParityTests` pins that every reported flag, rank range and grantable permission matches what the mutations accept.
- Role moves (`GET /api/v1/admin/roles/{id}/placements`, `PUT /api/v1/admin/roles/{id}/position`) go through the pure `RolePlacementCalculator` (Infrastructure/Identity), which reuses `RoleManageAuthority.EvaluateAuthority` and `RoleRankRules.FindViolation`/`RaiseRequiresVerifiedHolders` like `UpdateRoleAsync`. The server picks the rank, respaces whole levels the caller manages without reordering them, and commits in one serializable `CommitRoleChangeAsync` with a single save that writes every changed role's concurrency stamp (`roles_position_conflict` when roles keep changing). `RolePlacementParityTests` pins `canPlace`/`lockReason` to the move.
- Rank is resolved per request, so a re-rank rotates no stamps. A permission change on a role rotates holders' security stamps and clears their user and security-stamp cache entries; refresh tokens are kept so holders silently re-authenticate. Any new permission-mutating path must do the same.

## Audit

- `AuditEvent` is append-only, not a `BaseEntity`, no FK on `UserId` (users are hard-deleted), logged fire-and-forget (a failure never breaks the operation).
- Audit a saved change right after its commit, before any step that can throw, with `ct: CancellationToken.None`, and a rejected sign-in the same way: an event cancelled by a client disconnect stays pending and is lost unless a later save on the same context completes it. `LogAsync` saves the whole shared context, so never call it with an unsaved edit pending: if that edit fails, the event is dropped with it.
- `targetEntityType` from `AuditTargetTypes`, never a literal (the admin trail filters on it). Non-Guid ids (job ids, provider names) go in metadata. Platform actions add `authorityScope = AuditAuthorityScopes.Platform` as the last metadata key. Metadata via `JsonSerializer.Serialize`, never interpolation.

## Logging

- Serilog reaches OpenTelemetry through `writeToProviders: true`; never add `Serilog.Sinks.OpenTelemetry` (duplicates) or another logger provider. `Program.cs` calls `ClearProviders()` before `AddServiceDefaults` (later would drop the OTEL provider). `LoggerProviderTests` enforces.
- `Serilog.Log` is the console-only bootstrap logger (`preserveStaticLogger: true`); only `Program.cs` writes to it (`BootstrapLoggerTests`). Elsewhere use `ILogger<T>` or DI `Serilog.ILogger`.
- `RequestLogEnrichmentMiddleware` and the job dispatcher tag `UserId`/`ActorScope` via the `LogPropertyNames`/`ActorScopes` constants. Never an email or username in `LogContext`/`IDiagnosticContext`. A template's `{UserId}` overrides the context value, so `{UserId}` is only the actor; other users are `{TargetUserId}` (actor `{CallerUserId}`), the audit service uses `{AuditUserId}`. `LogTemplateTests` pins who may name `{UserId}`.

## Data

- Entities extend `BaseEntity` (audit fields set by `AuditingInterceptor`): private setters, invariants through methods, protected parameterless ctor. Soft delete only via `SoftDelete()`/`Restore()`.
- Configurations: `internal`, extend `BaseEntityConfiguration<T>`, override `ConfigureEntity`, auto-discovered. Default `public` schema; named schemas only for existing groups (`auth`, `audit`, `hangfire`). Enums: `HasConversion<string>()` + `HasComment` listing values. Booleans `Is*`/`Has*` in C#, prefix-free column via `HasColumnName`.
- `IBaseEntityRepository<T>` (soft-delete filter, open generic) unless a custom repo is needed; never expose `IQueryable` across layers; `IReadOnlyList<T>` on public interfaces; no string interpolation in LINQ/SQL.
- Roles and default permissions are seeded declaratively from `AppRoles.Definitions` (`SeedRolesAsync`, idempotent; built-in ranks converge on startup). No DB check constraint on `Roles.Scope` - startup convergence instead, because constraints break initialized databases.
- The template ships no migrations (`init.sh` creates `Initial`). A template schema change commits none; say "existing projects need a migration" in the PR Heads-up, release Upgrade notes and `docs/before-you-ship.md`. Derived projects: `dotnet tool restore`, then `dotnet ef migrations add {Name} --project src/backend/MyProject.Infrastructure --startup-project src/backend/MyProject.WebApi --output-dir Persistence/Migrations`. Only Development auto-migrates.

## Tests

- `Unit.Tests`: no mocks or DI. `Component.Tests`: `TestDbContextFactory.Create()` (InMemory), NSubstitute, `IdentityMockHelpers`. `Api.Tests`: `Fixtures/CustomWebApplicationFactory`. `Architecture.Tests`: layer dependencies, naming, visibility and IL-scanned guards (`RoleClaimReaderTests`, `LogTemplateTests`, `IdentityErrorDescriptionTests`, `BootstrapLoggerTests`, `AccessModifierTests`).
- InMemory does not translate queries like PostgreSQL; real-database tests use `[PostgresFact]`, which skips silently unless `TEST_POSTGRES_CONNECTION_STRING` is set. Some create and drop their own databases, so the connection's role needs `CREATEDB`.
- API tests run in the Testing environment (`appsettings.Testing.json`: jobs, email and caching off). Mocks live on the shared factory: a new service mock is a Substitute property, swapped in its registration and cleared in `ResetMocks()`; every test class ctor calls `_factory.ResetMocks()`.
- The CI `backend-build` job sets `TEST_POSTGRES_CONNECTION_STRING` for the test step using its PostgreSQL service.
- Auth headers from `TestAuth` (`Fixtures/TestAuthHandler.cs`): `User()`, `WithPermissions(...)`, `Admin(...)`, `Superuser()` (platform operator), `WithUserAndPermissions(id, ...)`; no header gives 401. 200/201 bodies assert against frozen records in `Api.Tests/Contracts/ResponseContracts.cs`.
- Options validation tests: `Component.Tests/Validation/` (WebApi options in `Api.Tests/Validation/`). Names `{Method}_{Scenario}_{Expected}`. No conditional tests (the one exception is the skip-by-default `OpenApiDocumentExportTests` that /gen-types runs). No new test frameworks or packages without asking.
