---
description: Add or change an API operation - a new controller action, request/response DTO, validator, mapper or service method behind an endpoint under src/backend/MyProject.WebApi/Features/. Covers the layer chain, test fixtures, audit, rate limit and type regeneration couplings.
user-invocable: true
---

Copy CreateRole end to end:

| Layer | File |
|---|---|
| Application interface + input | `src/backend/MyProject.Application/Features/Admin/IRoleManagementService.cs`, `Dtos/CreateRoleInput.cs` |
| Infrastructure service (`internal`) | `src/backend/MyProject.Infrastructure/Features/Admin/Services/RoleManagementService.cs` |
| WebApi request + validator | `src/backend/MyProject.WebApi/Features/Admin/Dtos/CreateRole/CreateRoleRequest.cs`, `CreateRoleRequestValidator.cs` |
| Mapper | `src/backend/MyProject.WebApi/Features/Admin/AdminMapper.cs` (`ToInput`) |
| Action | `AdminController.CreateRole` in `src/backend/MyProject.WebApi/Features/Admin/AdminController.cs` |
| Tests | `CreateRole_*` in `src/backend/tests/MyProject.Api.Tests/Controllers/AdminControllerTests.cs`, `src/backend/tests/MyProject.Component.Tests/Services/RoleManagementServiceTests.cs`; validator tests go in `src/backend/tests/MyProject.Api.Tests/Validators/` (copy `LoginRequestValidatorTests.cs`) |

CreateRole returns `Created(Url.Action(nameof(GetRole), new { id }), new CreatedResponse { Id = id })`: a root-relative Location to the read endpoint and the shared `CreatedResponse` body (`WebApi/Shared/`). A create without a read endpoint returns 201 with no Location, like `AuthController.Register`. Never `CreatedAtAction` or `Created(string.Empty, ...)`.

A success without a body returns `NoContent()` and declares 204, never a bodiless `Ok()` (`OpenApiSpecTests` fails on it).

## Couplings

- Classify each action with exactly one `[RequestScope(RequestScopeKind.…)]` from `MyProject.Infrastructure.Tenancy`. Choose the boundary and authorization together using [request scopes](../../../docs/multitenancy.md#request-scopes). An unclassified endpoint stops startup.
- Product endpoints extend `ApiController` (`[Authorize]`, `api/v1/...`). `api/auth/*` and `api/users` stay unversioned on purpose; do not move them.
- A new feature gets a C# 14 `extension(IServiceCollection)` DI extension (copy `AddAdminServices` in `Infrastructure/Features/Admin/Extensions/ServiceCollectionExtensions.cs`), called from `src/backend/MyProject.WebApi/Program.cs` next to the other `Add*Services` calls.
- Validators sit next to the request DTO and are discovered from the WebApi assembly.
- A string path parameter that needs format validation gets an `IRouteConstraint` in `src/backend/MyProject.WebApi/Routing/`, registered in the `options.ConstraintMap` block of `Program.cs` (example: `{jobId:jobId}` in `JobsController.cs`).
- A new service interface used by a controller gets a Substitute property on `src/backend/tests/MyProject.Api.Tests/Fixtures/CustomWebApplicationFactory.cs`, is swapped in its service registration, and is cleared in `ResetMocks()`.
- Every `[ProducesResponseType]` status gets a one-line `/// <response code="N">`; every 400/401/403/404 tag lists the `code` values the action can return, traced through the service (copy `ExternalAuthController.Unlink` or `AdminController.LockUser`, and the fixed pipeline wording from `.claude/rules/backend.md`). `OpenApiSpecTests` fails on an undocumented status and on a 4xx tag that names no known code.
- Do not declare 429 or the cross-origin 403 (`security_cross_origin_request_blocked`): `PipelineResponsesOperationTransformer` adds both (429 on every rate-limited operation, 403 on every POST, PUT, PATCH and DELETE, appended to a permission 403).
- A new 200/201 response DTO gets a frozen record in `src/backend/tests/MyProject.Api.Tests/Contracts/ResponseContracts.cs`.
- Name every response DTO, nested ones included, `*Response`: `ResponsePropertiesRequiredSchemaTransformer` marks its non-nullable properties `required`. A value that can be absent is `T?`, never an omitted property (`OpenApiSpecTests` fails otherwise).
- Mutating admin endpoints use `[EnableRateLimiting(RateLimitPolicies.AdminMutations)]` (/add-rate-limit, `.claude/skills/add-rate-limit/SKILL.md`); the 429 response is declared by the transformer.
- A permission-gated endpoint with a new permission: /add-permission (`.claude/skills/add-permission/SKILL.md`).
- Audited operations add a constant to `src/backend/MyProject.Application/Features/Audit/AuditActions.cs` (platform actions also record `AuditAuthorityScopes.Platform` in metadata, as in `JobManagementService`). The frontend needs a label in `src/frontend/src/lib/utils/audit.ts` and `audit_action_*` keys in every locale's `audit.json`; `audit.test.ts` fails without them, and CI runs it on backend-only changes through the frontend paths filter.
- Any request or response shape change is a public API change: check FILEMAP.md, then regenerate the frontend types with /gen-types (`.claude/skills/gen-types/SKILL.md`). Never hand-edit `v1.d.ts`.
