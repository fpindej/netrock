using MyProject.Application.Identity.Constants;

namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// Output representing a role with its user count for admin views.
/// </summary>
/// <param name="Id">The role's unique identifier.</param>
/// <param name="Name">The role name.</param>
/// <param name="Description">An optional description of the role's purpose.</param>
/// <param name="IsSystem">Whether this is a system-defined role that cannot be deleted or renamed.</param>
/// <param name="UserCount">The number of users assigned to this role.</param>
/// <param name="Permissions">
/// The permissions the role's stored claims effectively grant: platform-scope permissions on a
/// tenant-scope role and unknown values are left out.
/// </param>
/// <param name="Rank">The hierarchy rank. Higher rank means more authority. Built-in roles: User 100, Admin 200, Superuser 300; custom roles default to 0 and may be ranked below the platform roles.</param>
/// <param name="Scope">The role's authority scope. Custom roles are always tenant-scope.</param>
/// <param name="GrantsAllPermissions">
/// Whether the role implicitly grants every permission. Only a platform-scope role can: the flag is
/// reported as <c>false</c> for a tenant-scope role, on which it grants nothing.
/// </param>
public record AdminRoleOutput(
    Guid Id,
    string Name,
    string? Description,
    bool IsSystem,
    int UserCount,
    IReadOnlyList<string> Permissions,
    int Rank,
    RoleScope Scope,
    bool GrantsAllPermissions
);
