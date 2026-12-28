using Microsoft.AspNetCore.Authorization;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Identity.Services;

namespace MyProject.Infrastructure.Tenancy;

/// <summary>
/// Requires a current grant in the admitted workspace. Only the workspace handler can satisfy it:
/// the JWT, global permissions, the platform wildcard and role names never do.
/// </summary>
/// <param name="Permission">An exact workspace permission, see <see cref="IsGrantable"/>.</param>
public sealed record WorkspacePermissionRequirement(string Permission) : IAuthorizationRequirement
{
    /// <summary>Policy name prefix of <c>WorkspacePermission:{permission}</c>.</summary>
    public const string PolicyPrefix = "WorkspacePermission:";

    /// <summary>Whether a standalone attribute suffices. Delegation requires live actor, target and role checks.</summary>
    /// <param name="permission">The permission code.</param>
    /// <returns><c>true</c> only for an allowlisted workspace permission.</returns>
    public static bool IsGrantable(string permission) =>
        permission != AppPermissions.WorkspaceMembers.Manage && RolePermissionPolicy.WorkspaceGrants.Contains(permission);
}
