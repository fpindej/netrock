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
/// The role's platform permissions. Unknown or out-of-scope grants are omitted.
/// </param>
/// <param name="Rank">The platform hierarchy rank. Custom roles default to 0 and must rank below every built-in platform role.</param>
/// <param name="Scope">Platform for every role this API returns.</param>
/// <param name="GrantsAllPermissions">
/// Whether the role grants every platform permission.
/// </param>
/// <param name="CanManage">
/// Whether the caller may rename, re-rank, delete or change the permissions of the role. The same
/// value as <see cref="RoleDetailOutput.CanManage"/>.
/// </param>
/// <param name="CanEditDescription">
/// Whether the caller may edit the description. The same value as
/// <see cref="RoleDetailOutput.CanEditDescription"/>.
/// </param>
/// <param name="HeldByCaller">Whether the caller holds the role.</param>
/// <param name="LockReason">
/// Why the caller cannot manage the role, or <c>null</c> when <paramref name="CanManage"/> is true.
/// An open set: treat a value you do not know as locked.
/// </param>
/// <param name="MissingPermissions">
/// The permissions the role grants that the caller does not hold. Empty unless
/// <paramref name="LockReason"/> is <see cref="RoleLockReason.PermissionsNotHeld"/>; empty with that
/// reason means the role grants all permissions.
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
    bool GrantsAllPermissions,
    bool CanManage,
    bool CanEditDescription,
    bool HeldByCaller,
    RoleLockReason? LockReason,
    IReadOnlyList<string> MissingPermissions
);
