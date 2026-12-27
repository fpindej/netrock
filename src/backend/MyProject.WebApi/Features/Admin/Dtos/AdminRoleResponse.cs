using JetBrains.Annotations;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Identity.Constants;

namespace MyProject.WebApi.Features.Admin.Dtos;

/// <summary>
/// Represents a role with its associated user count.
/// </summary>
public class AdminRoleResponse
{
    /// <summary>
    /// The unique identifier of the role.
    /// </summary>
    public Guid Id { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The name of the role.
    /// </summary>
    public string Name { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>
    /// An optional description of the role's purpose.
    /// </summary>
    public string? Description { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Whether this is a system-defined role that cannot be deleted or renamed.
    /// </summary>
    public bool IsSystem { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The number of users assigned to this role.
    /// </summary>
    public int UserCount { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The role's platform permissions. Unknown or out-of-scope grants are omitted.
    /// </summary>
    public IReadOnlyList<string> Permissions { [UsedImplicitly] get; [UsedImplicitly] init; } = [];

    /// <summary>
    /// The platform hierarchy rank. Custom roles default to 0 and must rank below every built-in platform role.
    /// </summary>
    public int Rank { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Platform for every role this API returns. Workspace roles are managed separately.
    /// </summary>
    public RoleScope Scope { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Whether this role grants every platform permission. It grants no workspace membership.
    /// </summary>
    public bool GrantsAllPermissions { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Whether the caller may rename, re-rank, delete or change the permissions of this role. The
    /// same value as canManage on the role detail. Server-authoritative.
    /// </summary>
    public bool CanManage { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Whether the caller may edit this role's description. The same value as canEditDescription on
    /// the role detail. Server-authoritative.
    /// </summary>
    public bool CanEditDescription { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Whether the caller holds this role.
    /// </summary>
    public bool HeldByCaller { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Why the caller cannot manage this role, or null when canManage is true. Checked in order:
    /// RankAboveCaller (the role ranks above the caller), RankEqualsCaller (the same rank; managing
    /// needs a strictly higher one), PermissionsNotHeld (the role grants a permission the caller
    /// does not hold), RolesManageNotHeld (the caller lacks the platform.roles.manage permission). An open
    /// set: later versions may add values, so treat a value you do not know as locked.
    /// </summary>
    public RoleLockReason? LockReason { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The permissions this role grants that the caller does not hold. Empty unless lockReason is
    /// PermissionsNotHeld; empty with that reason means the role grants all permissions.
    /// </summary>
    public IReadOnlyList<string> MissingPermissions { [UsedImplicitly] get; [UsedImplicitly] init; } = [];
}
