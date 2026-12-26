using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using MyProject.Application.Tenancy;

namespace MyProject.Infrastructure.Tenancy;

/// <summary>
/// Satisfies <see cref="WorkspacePermissionRequirement"/> from the authority admitted for this request.
/// The workspace comes from the tenant context and the account from the principal being authorized,
/// so a principal or scope other than the admitted one gets nothing. Never falls back to JWT claims.
/// </summary>
internal sealed class WorkspacePermissionAuthorizationHandler(ITenantContext tenant, WorkspaceAdmission admission)
    : AuthorizationHandler<WorkspacePermissionRequirement>
{
    /// <inheritdoc />
    protected override Task HandleRequirementAsync(AuthorizationHandlerContext context,
        WorkspacePermissionRequirement requirement)
    {
        if (tenant.Current is { Kind: TenantScopeKind.Tenant, TenantId: { } workspaceId }
            && admission.Authority is { } authority
            && Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var accountId)
            && WorkspacePermissionRequirement.IsGrantable(requirement.Permission)
            && authority.HasPermission(workspaceId, accountId, authority.MembershipId, requirement.Permission))
        {
            context.Succeed(requirement);
        }

        return Task.CompletedTask;
    }
}
