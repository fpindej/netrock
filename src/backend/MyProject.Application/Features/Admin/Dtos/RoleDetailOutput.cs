using MyProject.Application.Identity.Constants;

namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// Detailed role output including permissions and user count.
/// </summary>
/// <param name="Id">The role's unique identifier.</param>
/// <param name="Name">The role name.</param>
/// <param name="Description">An optional description of the role's purpose.</param>
/// <param name="IsSystem">Whether this is a system-defined role that cannot be deleted or renamed.</param>
/// <param name="Permissions">
/// The role's platform permissions. Unknown or out-of-scope grants are omitted, so saving this list back removes them.
/// </param>
/// <param name="UserCount">The number of users assigned to this role.</param>
/// <param name="Rank">The platform hierarchy rank. Custom roles default to 0 and must rank below every built-in platform role.</param>
/// <param name="Scope">
/// Platform for every role this API returns.
/// </param>
/// <param name="GrantsAllPermissions">
/// Whether the role grants every platform permission.
/// </param>
/// <param name="CanManage">
/// Whether the caller may rename, re-rank, delete or change the permissions of the role: they hold
/// the <c>platform.roles.manage</c> permission and pass the role authority rule (rank strictly above the
/// role's rank and holding every permission the role grants). Role-intrinsic protections (system
/// roles cannot be renamed, re-ranked or deleted, a platform-operator role's permissions are fixed)
/// still apply on top, a new rank must stay strictly below the caller's rank, and a role with assigned users cannot be deleted (see <paramref name="UserCount"/>).
/// </param>
/// <param name="CanEditDescription">
/// Whether the caller may edit the description: they hold the <c>platform.roles.manage</c> permission and
/// either <paramref name="CanManage"/> is true or they hold the role themselves (description-only
/// edits of a held role are exempt from the authority rule).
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
/// <param name="RankRange">
/// The ranks the caller may give the role, or <c>null</c> when the rank cannot be changed: the
/// caller cannot manage the role, or it is a system role.
/// </param>
/// <param name="HasUnverifiedHolders">
/// Whether a user holding the role has no verified email, in which case raising the rank above its
/// current value (and above <c>0</c>) fails with <c>roles_rank_requires_verified_holders</c>.
/// <c>null</c> when not evaluated, because <paramref name="RankRange"/> is <c>null</c>.
/// </param>
/// <param name="GrantablePermissions">
/// The permissions the caller may grant the role: those the role's scope allows and the caller
/// holds. Empty unless <paramref name="CanManage"/> is true and the role is not a platform-operator
/// role, whose permissions are fixed.
/// </param>
public record RoleDetailOutput(
    Guid Id,
    string Name,
    string? Description,
    bool IsSystem,
    IReadOnlyList<string> Permissions,
    int UserCount,
    int Rank,
    RoleScope Scope,
    bool GrantsAllPermissions,
    bool CanManage,
    bool CanEditDescription,
    bool HeldByCaller,
    RoleLockReason? LockReason,
    IReadOnlyList<string> MissingPermissions,
    RankRangeOutput? RankRange,
    bool? HasUnverifiedHolders,
    IReadOnlyList<string> GrantablePermissions
);
