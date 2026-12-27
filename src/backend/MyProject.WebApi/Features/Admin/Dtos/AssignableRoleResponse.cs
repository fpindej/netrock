using JetBrains.Annotations;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Identity.Constants;

namespace MyProject.WebApi.Features.Admin.Dtos;

/// <summary>
/// A role the user does not hold, with whether the caller may assign it to them.
/// </summary>
public class AssignableRoleResponse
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
    /// Whether the caller may assign this role to the user. Server-authoritative.
    /// </summary>
    public bool CanAssign { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Why the caller cannot assign this role, or null when canAssign is true. Checked in order:
    /// SelfAssignment (the user is the caller), TargetNotOutranked (the caller's rank is not strictly
    /// above the user's), RankAboveCaller and RankEqualsCaller (the role ranks at or above the
    /// caller), PermissionsNotHeld (the role grants a permission the caller does not hold),
    /// EmailNotVerified (the role is ranked above 0 and the user's email is not verified). An open
    /// set: later versions may add values, so treat a value you do not know as locked.
    /// </summary>
    public RoleAssignmentLockReason? LockReason { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The permissions this role grants that the caller does not hold. Empty unless lockReason is
    /// PermissionsNotHeld and the caller holds platform.roles.view; empty with that reason otherwise, or when
    /// the role grants all permissions.
    /// </summary>
    public IReadOnlyList<string> MissingPermissions { [UsedImplicitly] get; [UsedImplicitly] init; } = [];
}
