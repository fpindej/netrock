---
description: "Backend convention reference (.NET 10 / C# 13). Auto-injected into backend-aware agents - not user-invocable."
user-invocable: false
---

# Backend Conventions (.NET 10 / C# 13)

## Project Structure

```
src/backend/
├── MyProject.Shared/              # Result, Error, ErrorType, ErrorMessages (zero deps)
├── MyProject.Domain/Entities/     # Business entities (BaseEntity)
├── MyProject.Application/         # Interfaces, DTOs, service contracts
│   ├── Features/{Feature}/I{Feature}Service.cs
│   ├── Features/{Feature}/Dtos/{Operation}Input.cs, {Entity}Output.cs
│   ├── Identity/IUserService.cs, IUserContext.cs
│   └── Identity/Constants/AppRoles.cs, AppPermissions.cs
├── MyProject.Infrastructure/      # Implementations (all internal)
│   ├── Features/{Feature}/Services/, Configurations/, Extensions/
│   └── Persistence/MyProjectDbContext.cs
├── MyProject.ServiceDefaults/     # Aspire shared: OTEL, service discovery, resilience
├── MyProject.AppHost/             # Aspire orchestrator (local dev only)
└── MyProject.WebApi/              # Entry point
    ├── Features/{Feature}/{Feature}Controller.cs, {Feature}Mapper.cs
    ├── Features/{Feature}/Dtos/{Operation}/{Operation}Request.cs + Validator
    ├── Authorization/             # RequirePermission, PermissionPolicyProvider
    └── Shared/                    # ApiController, ProblemFactory, ValidationConstants
```

## C# Conventions

### Access Modifiers

| Item | Modifier |
|---|---|
| Domain entities, Application interfaces/DTOs | `public` |
| Infrastructure services, EF configs, mappers | `internal` |
| WebApi controllers, request/response DTOs | `public` |

### Key Rules

- **Nullability**: `string.Empty` for required, `string?` for optional. Express nullability in the type system.
- **Collections**: Prefer `IReadOnlyList<T>` on public interfaces. Avoid exposing `List<T>` or `T[]` directly.
- **Time**: `TimeProvider` registered as `TimeProvider.System` singleton.
- **NuGet**: To add a package: `<PackageVersion Include="Pkg" Version="X.Y.Z" />` in `Directory.Packages.props`, `<PackageReference Include="Pkg" />` in `.csproj`.

## Entity Definition

New entities should extend `BaseEntity` (provides `Id`, `CreatedAt/By`, `UpdatedAt/By`, `IsDeleted`, `DeletedAt/By` - all set by `AuditingInterceptor` automatically) and use `BaseEntityRepository<T>` for data access.

Rules:
- Private setters, enforce invariants through methods
- Protected parameterless ctor for EF Core
- Derived entity ctor sets `Id = Guid.NewGuid()` (via `protected init`)
- Boolean naming: `Is*`/`Has*` in C#, prefix-free column names via `HasColumnName`
- Soft delete via `entity.SoftDelete()` / `entity.Restore()` - never set `IsDeleted` directly

## Audit Trail

`AuditEvent` is append-only, does NOT extend `BaseEntity`. No FK on `UserId` (users are hard-deleted). Fire-and-forget logging - failures never break operations.

```csharp
await auditService.LogAsync(AuditActions.AdminAssignRole, userId: callerId,
    targetEntityType: AuditTargetTypes.User, targetEntityId: targetId,
    metadata: JsonSerializer.Serialize(new { role = input.Role }), ct: cancellationToken);
```

Use the `AuditTargetTypes` constants for `targetEntityType`, never string literals: the admin user audit trail filters target matches by type.

Platform actions (jobs, OAuth provider configuration, anything that changes the platform rather than one tenant's data) add `authorityScope = AuditAuthorityScopes.Platform` as the last metadata key. Ids that are not user or role Guids (job ids, provider names) go in metadata, not in the target. Every new `AuditActions` constant needs a frontend label: `audit.test.ts` fails without one.

Always serialize metadata with `JsonSerializer.Serialize` - never string interpolation (JSON injection risk).

## EF Core

Configurations inherit `BaseEntityConfiguration<T>` (`public abstract`), override `ConfigureEntity`. Mark derived configurations `internal`. Auto-discovered via `ApplyConfigurationsFromAssembly()`.

- Default `public` schema. Named schemas only for existing grouped features (e.g., `"auth"`).
- `.HasComment()` on all enum columns documenting values.
- Seeding: roles and their default permissions via `AppRoles.Definitions` (declarative, idempotent upsert in `SeedRolesAsync()`).

Migration command:
```bash
dotnet ef migrations add {Name} \
  --project src/backend/MyProject.Infrastructure \
  --startup-project src/backend/MyProject.WebApi \
  --output-dir Persistence/Migrations
```

## Result Pattern

```csharp
// Success
return Result<Guid>.Success(entity.Id);

// Static error (code + message) - always an ErrorMessages entry
return Result.Failure(ErrorMessages.Admin.UserNotFound, ErrorType.NotFound);

// Runtime values go in server-side logs, never in client responses
logger.LogWarning("Operation failed for user '{TargetUserId}': {Errors}", userId, errors);
return Result.Failure(ErrorMessages.Admin.DeleteFailed);
```

| ErrorType | HTTP | When |
|---|---|---|
| *(omit - default)* | 400 | Validation / business rule failures |
| `ErrorType.Unauthorized` | 401 | Auth / token failures |
| `ErrorType.Forbidden` | 403 | Authenticated but insufficient privileges |
| `ErrorType.NotFound` | 404 | Entity not found |

Controller: `ProblemFactory.Create(result.Error, result.ErrorType)` for failures. `result.Error` is an `Error` record (`Code`, `Message`); the factory writes `Message` to `detail` and `Code` to the `code` extension.

## Service Pattern

1. **Application**: `public interface I{Feature}Service` + `record` DTOs (Input/Output)
2. **Infrastructure**: `internal class {Feature}Service(deps...) : I{Feature}Service` - primary ctor, `IOptions<T>` for config
3. **DI extension**: C# 13 `extension(IServiceCollection)` syntax, called from `Program.cs`

## DTO Naming

| Layer | Pattern | Example |
|---|---|---|
| WebApi Request | `{Operation}Request` | `LoginRequest` |
| WebApi Response | `{Entity}Response` | `UserResponse` |
| Application Input | `{Operation}Input` | `RegisterInput` |
| Application Output | `{Entity}Output` | `UserOutput` |

Mappers: `internal static class {Feature}Mapper` with extension methods (`request.ToInput()`, `output.ToResponse()`).

WebApi response DTOs: classes with `init` properties and `[UsedImplicitly]` from JetBrains.Annotations.

## Controller Conventions

- Product endpoints extend `ApiController` (`[Authorize]`, route `api/v1/[controller]`). Every feature a fork builds goes here, versioned.
- Platform endpoints are unversioned on purpose: authentication (`api/auth/*`) and the signed-in user's own account (`api/users`). They belong to the platform, not to the product API, so they never move under `/api/v1`. Do not report this as an inconsistency.
- Public endpoints use `ControllerBase` directly
- Include `/// <summary>`, `[ProducesResponseType]` per status code, and `CancellationToken` as last param
- Never `/// <param name="cancellationToken">` - it leaks into OAS `requestBody.description`
- File uploads: `[FromForm]` with `IFormFile`, `[Consumes("multipart/form-data")]`, `[RequestSizeLimit(bytes)]`
- Error responses: use `ProblemFactory.Create()` - avoid `NotFound()`, `BadRequest()`, or anonymous objects
- Success responses: `Ok(response)`, `Created(string.Empty, response)`
- `[ProducesResponseType]` without `typeof(...)` on error codes (400, 401, 403, 404, 429)

## Validation

FluentValidation auto-discovered from WebApi assembly. Co-locate validators with request DTOs.

| Rule Type | Convention |
|---|---|
| New passwords | `MinimumLength(6)` + lowercase + uppercase + digit rules |
| Existing passwords | `NotEmpty()` + `MaximumLength(255)` only |
| Optional fields | `.When(x => !string.IsNullOrEmpty(x.Field))` |
| URL fields | `Uri.TryCreate` + restrict to `http`/`https` schemes |
| Shared patterns | Extract to `ValidationConstants.cs` |

## Error Messages and Codes

- Client-facing errors are centralized as `static readonly Error` entries in `ErrorMessages.cs` nested classes. `Error(Code, Message)` pairs a stable, machine-readable snake_case code with the human-readable message.
- Codes are derived from the declaring location: `{nested_class}_{field_name}` in snake_case (`ErrorMessages.ExternalAuth.StateExpired` -> `external_auth_state_expired`). `ErrorMessagesTests` enforces the pattern and global uniqueness. Codes are part of the public contract: when renaming a constant, keep the old wire code (add it to `FrozenRenamedCodes` in `ErrorMessagesTests`) and note "wire code frozen for API compatibility" in its XML doc.
- Every `ProblemDetails` response carries the code in the `code` extension (`ProblemFactory` for controllers/middleware, `ProblemFactory.EnsureCode` in `AddProblemDetails` for framework-generated bodies: `validation_failed` for model validation, snake_case reason phrase such as `not_found` otherwise). `ProblemDetailsSchemaTransformer` documents it in OpenAPI.
- Codes are a public contract: adding one is additive, renaming or removing one is a breaking change for API consumers (frontend maps on codes, not on `detail` text).
- Runtime values (role names, user IDs, framework errors): log server-side via `ILogger`, never in `Result.Failure()`
- Identity errors: log the error `.Code` values server-side, return a static `ErrorMessages` entry to the client - never echo `.Description` (it can embed emails and enables account enumeration). No exceptions: register, change-password, and reset-password all return static messages; client-side validators provide the detailed password-policy feedback.
- To add: create `public static readonly Error X = new("{class}_{x}", "...")` in the matching `ErrorMessages.cs` nested class. Dynamic values go in logs, not in Result.

## Authorization

### Permission System

Atomic permissions via `[RequirePermission("permission.name")]` on controller actions. Permissions stored as role claims, embedded in JWT as `"permission"` claims.

- `AppPermissions.cs`: constants discovered via reflection (`AppPermissions.All`)
- `PermissionAuthorizationHandler` delegates to `PermissionEvaluator.HasPermission` (exact match, or the wildcard claim that only a platform operator role receives); no role-name special cases
- Never class-level `[Authorize(Roles)]` on controllers using permissions
- Authority flows only through `PermissionEvaluator` (via `[RequirePermission]` or `IUserContext.HasPermission`), `IRoleAuthorityResolver`, the guards (`PermissionEscalationGuard`, `IPlatformOperatorGuard`) and the pure rules (`RoleManageAuthority`, `UserAssignmentAuthority`, `RolePlacementCalculator`), whose read layers feed the read models - never branch on a role name and never add an operator bypass in a service
- `RoleAuthorityRules.IsPlatformOperatorRole` is the only test for the platform operator - `GrantsAllPermissions` alone grants nothing
- Read stored role claims for authority or API output only through `RolePermissionPolicy.Effective`; a method that only replaces, adds or revokes claims reads them raw. `RoleClaimReaderTests` fails on any raw access it does not list: add a reader to `FilteringReaders` and a writer to `Writers`
- Every `AppPermissions` class declares `[PermissionScope]` - a platform-scope permission is never granted to, or effective on, a tenant-scope role
- To add a role: add a `RoleDefinition` (with `Scope`, usually `RoleScope.Tenant`) to `AppRoles.Definitions` - startup validation and the seeder pick it up.

### Role Hierarchy

`Superuser` (300) > `Admin` (200) > `User` (100); custom roles default to 0 and may be ranked in between (at least 0, below every platform role's rank: `RoleRankRules`, also a startup abort). Every check reads the stored `ApplicationRole.Rank`, never a name. Enforced by Admin service:
- Cannot manage users at/above your rank
- Cannot assign/remove roles at/above your rank
- Cannot modify your own roles, lock yourself, or delete yourself
- The rank and escalation rules for users and role assignment live in `UserAssignmentAuthority` (`AdminService` mutations use its inner layer; `GET /api/v1/admin/users/{id}/role-assignment` its read layer, so a `canAssign`/`canRemove` flag never disagrees with the mutation); the self-action checks stay in `AdminService`
- Role CRUD (`RoleManagementService`): update, delete and set-permissions require rank strictly above the role's rank **and** holding every permission the role effectively grants (unranked custom roles are rank 0, so the second check is what protects them). Failures are `roles_rank_insufficient` (400) and `roles_target_permissions_unheld` (403), checked after the system-role and fixed-permission rules and before name, user-count and permission validation. A description-only edit of a role the caller holds is exempt. Setting a custom role's rank (create or update) also requires the new rank below the caller's (`roles_rank_insufficient`) and inside the tenant range (`roles_rank_out_of_range`); a system role's rank is fixed (`roles_system_role_rank_cannot_be_changed`). Raising a role above 0 fails while a holder's email is unverified (`roles_rank_requires_verified_holders`); `AdminService.AssignRoleAsync` writes the role's concurrency stamp on every assignment of a custom role, so an assignment and a re-rank cannot race (neither past the email check nor past the caller's rank). Rank is resolved per request, so a rank change rotates no stamps. The rule lives once in `RoleManageAuthority` (Infrastructure/Identity, pure, never logs): the mutations map `EvaluateAuthority` to the codes above, and the role list and detail report `Evaluate` (`canManage`, `canEditDescription`, `heldByCaller`, `lockReason`, `missingPermissions`; both flags also require `roles.manage`). Read models never re-derive the rule, and `RoleAuthorityParityTests` pins that every reported flag, rank range and grantable permission matches what the mutations accept. Moving a role relative to other roles (`GET /api/v1/admin/roles/{id}/placements`, `PUT /api/v1/admin/roles/{id}/position`) goes through the pure `RolePlacementCalculator` (Infrastructure/Identity), which reuses `RoleManageAuthority.EvaluateAuthority` and `RoleRankRules.FindViolation`/`RaiseRequiresVerifiedHolders` (the same helpers `UpdateRoleAsync` uses); the server picks the rank, respaces whole levels the caller manages to make room without reordering them, and runs the move in one serializable `CommitRoleChangeAsync` with a single save that writes every changed role's concurrency stamp (`roles_position_conflict` when the roles keep changing). `RolePlacementParityTests` pins that every `canPlace`/`lockReason` matches the move.

Permission changes on a role -> rotate the holders' security stamps + clear their user and security-stamp cache entries; refresh tokens are kept, so holders silently re-authenticate instead of being logged out.

## Repository Pattern

`IBaseEntityRepository<T>` provides CRUD with automatic soft-delete filtering (global query filter). Open generic registration covers basic entities.

Custom repositories: extend `IBaseEntityRepository<T>` in Application, implement in Infrastructure with `BaseEntityRepository<T>`. Avoid exposing `IQueryable` across layer boundaries.

Pagination: `Paginate(int pageNumber, int pageSize)` extension on `IQueryable<T>` returns `IQueryable<T>` (applies `Skip`/`Take`).

## Caching

`HybridCache` (.NET built-in) provides L1 in-process caching with stampede protection. Keys defined in `CacheKeys` constants. `UserCacheInvalidationInterceptor` auto-clears user cache on entity changes.

## File Storage

`IFileStorageService` - generic S3-compatible interface (`Upload`, `Download`, `Delete`, `Exists`). Implementation: `S3FileStorageService` (works with RustFS locally, any S3-compatible provider in production).

**Uploading files from a controller:**
1. Accept `IFormFile` via `[FromForm]` + `[Consumes("multipart/form-data")]` + `[RequestSizeLimit]`
2. Read to `byte[]` in the controller: `using var ms = new MemoryStream(); await file.CopyToAsync(ms); var data = ms.ToArray();`
3. Pass to the service for validation/processing
4. Store via `fileStorageService.UploadAsync(key, data, contentType, ct)` - returns `Result`

**Storage keys:** Use `{feature}/{id}.{ext}` pattern (e.g., `avatars/{userId}.webp`).

## Email Templates

Fluid (Liquid) templates with 3-file pattern (`{name}.liquid`, `{name}.subject.liquid`, `{name}.text.liquid`). See the `/add-email-template` skill for full template patterns and model records.

## OpenAPI

- `/// <summary>` on every controller action and DTO property -> generates OAS descriptions
- `[ProducesResponseType]` declares all possible status codes per action
- `EnumSchemaTransformer` auto-documents enum values
- `NullableReferenceDescriptionTransformer` lifts the description of a nullable enum or class property (`oneOf: [null, $ref]`) onto the property, where client generators read it
- Scalar UI at `/scalar/v1` (development only)

## Options Pattern

```csharp
public sealed class {Name}Options
{
    public const string SectionName = "{Section}";

    /// <summary>Gets or sets the ...</summary>
    [Required]
    public string Value { get; init; } = string.Empty;
}
```

Register with `BindConfiguration`, `ValidateDataAnnotations`, `ValidateOnStart`.

## Testing

| Project | Tests | Dependencies |
|---|---|---|
| `Unit.Tests` | Pure logic (Shared, Domain, Application) | None - no mocks, no DI |
| `Component.Tests` | Service business logic | `TestDbContextFactory` (InMemory), `NSubstitute`, `IdentityMockHelpers` |
| `Api.Tests` | Full HTTP pipeline (routes, auth, status codes) | `CustomWebApplicationFactory`, `TestAuthHandler` |
| `Architecture.Tests` | Layer deps, naming, visibility | NetArchTest |

API test auth: `"Authorization", "Test"` (basic user), `TestAuth.WithPermissions(...)` (specific perms), `TestAuth.Superuser()`.

Response contracts: frozen records in `Contracts/ResponseContracts.cs` - deserialize and assert key fields.

## Aspire (Local Development)

Run: `dotnet run --project src/backend/MyProject.AppHost` - launches PostgreSQL, RustFS, MailPit, API, and Frontend. See `/add-aspire-dep` skill for adding dependencies.

**Logging gotcha**: Serilog bridges to OTEL via `writeToProviders: true` - do NOT add `Serilog.Sinks.OpenTelemetry` (causes duplicate logs). `writeToProviders` hands every event to each registered `ILoggerProvider`, so `Program.cs` calls `builder.Logging.ClearProviders()` before `AddServiceDefaults` (Serilog owns the console; clearing later would drop the OpenTelemetry provider). Do not add another logger provider - it would receive every event too (`LoggerProviderTests` enforces).

**Static logger**: `Serilog.Log` is the console-only bootstrap logger (`preserveStaticLogger: true`) and only `Program.cs` writes to it (`BootstrapLoggerTests` enforces). Everywhere else, log through `ILogger<T>` or the DI `Serilog.ILogger`, so the events follow `Serilog:MinimumLevel` and reach OpenTelemetry.

**Actor tags**: `RequestLogEnrichmentMiddleware` and the job dispatcher tag logs with `UserId` and `ActorScope`; use the `LogPropertyNames` and `ActorScopes` constants (Infrastructure/Logging) for these, never literals. Never put an email or username into `LogContext` or `IDiagnosticContext`. A message template that names its own `{UserId}` overrides the context value on that event, so name `{UserId}` only for the actor (the self-service caller) and `{TargetUserId}` for any other user, such as an admin target (with the actor as `{CallerUserId}`) or the account of an anonymous flow. The audit service names the user its event records `{AuditUserId}`, because on an anonymous sign-in failure that is the targeted account, not the actor. `LogTemplateTests` (Architecture.Tests) pins the methods allowed to name `{UserId}`.
