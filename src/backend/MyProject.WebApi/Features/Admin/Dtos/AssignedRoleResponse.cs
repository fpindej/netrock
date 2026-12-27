using JetBrains.Annotations;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Identity.Constants;

namespace MyProject.WebApi.Features.Admin.Dtos;

/// <summary>
/// A role the user holds, with whether the caller may remove it. Removal has no
/// permission-escalation check, so unlike an assignable role it has no missingPermissions.
/// </summary>
public class AssignedRoleResponse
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
    /// The hierarchy rank of the role.
    /// </summary>
    public int Rank { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Platform for every role this API returns. Workspace roles are managed separately.
    /// </summary>
    public RoleScope Scope { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Whether this is a system-defined role.
    /// </summary>
    public bool IsSystem { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Whether the caller may remove this role from the user. Server-authoritative. A removal can
    /// still fail with admin_last_role_holder when it would leave no platform operator, which only
    /// the removal itself can tell.
    /// </summary>
    public bool CanRemove { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Why the caller cannot remove this role, or null when canRemove is true. Checked in order:
    /// AssignRolesNotHeld (the caller lacks the platform.users.assign_roles permission), SelfAssignment (the
    /// user is the caller), TargetNotOutranked (the caller's rank is not strictly above the user's),
    /// RankAboveCaller and RankEqualsCaller (the role ranks at or above the caller). An open set:
    /// later versions may add values, so treat a value you do not know as locked.
    /// </summary>
    public RoleAssignmentLockReason? LockReason { [UsedImplicitly] get; [UsedImplicitly] init; }
}
