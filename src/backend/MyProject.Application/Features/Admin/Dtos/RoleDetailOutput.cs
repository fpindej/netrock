namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// Detailed role output including permissions and user count.
/// </summary>
/// <param name="Id">The role's unique identifier.</param>
/// <param name="Name">The role name.</param>
/// <param name="Description">An optional description of the role's purpose.</param>
/// <param name="IsSystem">Whether this is a system-defined role that cannot be deleted or renamed.</param>
/// <param name="Permissions">The permission claim values assigned to this role.</param>
/// <param name="UserCount">The number of users assigned to this role.</param>
/// <param name="Rank">The hierarchy rank. Higher rank means more authority; custom roles have rank 0.</param>
/// <param name="GrantsAllPermissions">Whether the role implicitly grants every permission.</param>
/// <param name="CanManage">
/// Whether the caller may rename, delete or change the permissions of the role: they hold the
/// <c>roles.manage</c> permission and pass the role authority rule (rank strictly above the
/// role's rank and holding every permission the role grants). Role-intrinsic protections (system
/// roles cannot be renamed or deleted, grants-all permissions are fixed) still apply on top, and a
/// role with assigned users cannot be deleted (see <paramref name="UserCount"/>).
/// </param>
/// <param name="CanEditDescription">
/// Whether the caller may edit the description: they hold the <c>roles.manage</c> permission and
/// either <paramref name="CanManage"/> is true or they hold the role themselves (description-only
/// edits of a held role are exempt from the authority rule).
/// </param>
public record RoleDetailOutput(
    Guid Id,
    string Name,
    string? Description,
    bool IsSystem,
    IReadOnlyList<string> Permissions,
    int UserCount,
    int Rank,
    bool GrantsAllPermissions,
    bool CanManage,
    bool CanEditDescription
);
