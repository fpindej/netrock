using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Tenancy;
using MyProject.WebApi.Authorization;

namespace MyProject.Api.Tests.Routing.Workspaces;

/// <summary>What a workspace action observes after admission and authorization.</summary>
public sealed record WorkspaceProbe(TenantScopeKind Scope, Guid? TenantId, bool GlobalPermission, bool GlobalPolicy);

/// <summary>The role and permission claims an action's request principal carries after authentication.</summary>
public sealed record AuthorityProbe(TenantScopeKind Scope, string[] Roles, string[] Permissions);

/// <summary>
/// Test-only workspace actions, added to <see cref="WorkspaceAdmissionFactory"/> alone, so the production
/// host and its OpenAPI document never contain them. Each reports the scope and whether a global
/// permission check would pass, through both <see cref="IUserContext"/> and an imperative policy.
/// </summary>
[ApiController]
[Authorize]
[Route("api/v1/t/{tenantId:workspaceId}/probe")]
public sealed class WorkspaceProbeController(ITenantContext tenant, IUserContext user, IAuthorizationService authorization)
    : ControllerBase
{
    internal const string ControlPath = "/api/v1/workspace-probe-control";
    internal const string LegacyPath = "/api/v1/authority-probe/legacy";
    internal const string PlatformPath = "/api/v1/authority-probe/platform";

    [HttpGet]
    [RequestScope(RequestScopeKind.Workspace)]
    public Task<WorkspaceProbe> Member() => ProbeAsync();

    [HttpGet("roles")]
    [RequestScope(RequestScopeKind.Workspace)]
    [RequireWorkspacePermission(AppPermissions.Roles.View)]
    public Task<WorkspaceProbe> Roles() => ProbeAsync();

    [HttpGet("assistant")]
    [RequestScope(RequestScopeKind.Workspace)]
    [RequireWorkspacePermission(AppPermissions.Assistant.Use)]
    public Task<WorkspaceProbe> Assistant() => ProbeAsync();

    /// <summary>The same checks outside a workspace, as a control for the global guards.</summary>
    [HttpGet(ControlPath)]
    [RequestScope(RequestScopeKind.Account)]
    public Task<WorkspaceProbe> Control() => ProbeAsync();

    /// <summary>A single-installation action, which keeps the account's full legacy authority until activation.</summary>
    [HttpGet(LegacyPath)]
    [RequestScope(RequestScopeKind.Legacy)]
    public AuthorityProbe Legacy() => Authority();

    /// <summary>A platform action, authorized only by a platform-scope permission held through a platform role.</summary>
    [HttpGet(PlatformPath)]
    [RequestScope(RequestScopeKind.Platform)]
    [RequirePermission(AppPermissions.Jobs.View)]
    public AuthorityProbe Platform() => Authority();

    private AuthorityProbe Authority() => new(tenant.Current.Kind,
        User.FindAll(ClaimTypes.Role).Select(c => c.Value).Order(StringComparer.Ordinal).ToArray(),
        User.FindAll(AppPermissions.ClaimType).Select(c => c.Value).Order(StringComparer.Ordinal).ToArray());

    private async Task<WorkspaceProbe> ProbeAsync()
    {
        var policy = await authorization.AuthorizeAsync(User, PermissionPolicyProvider.Prefix + AppPermissions.Roles.View);
        return new WorkspaceProbe(tenant.Current.Kind, tenant.Current.TenantId,
            user.HasPermission(AppPermissions.Roles.View), policy.Succeeded);
    }
}
