using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Identity.Services;

namespace MyProject.Infrastructure.Features.Admin.Services;

/// <summary>
/// Why the user authority rule refuses a caller, in the order the rule checks it.
/// </summary>
internal enum UserAssignmentFailure
{
    /// <summary>The caller's rank is not strictly above the target user's rank.</summary>
    TargetNotOutranked,

    /// <summary>The role's rank is above the caller's rank.</summary>
    RankAboveCaller,

    /// <summary>The role's rank equals the caller's rank.</summary>
    RankEqualsCaller,

    /// <summary>The role grants a permission the caller does not hold.</summary>
    PermissionsNotHeld
}

/// <summary>
/// Whether the caller may assign or remove one role, as the user role-assignment read model reports it.
/// </summary>
/// <param name="Allowed">Whether the caller may assign (or remove) the role.</param>
/// <param name="LockReason">The first reason the caller may not, or <c>null</c> when they may.</param>
/// <param name="MissingPermissions">
/// The permissions the role grants that the caller does not hold, without the wildcard. Empty unless
/// <paramref name="LockReason"/> is <see cref="RoleAssignmentLockReason.PermissionsNotHeld"/> and the
/// missing permissions were asked for.
/// </param>
internal sealed record RoleAssignmentDecision(
    bool Allowed,
    RoleAssignmentLockReason? LockReason,
    IReadOnlyList<string> MissingPermissions);

/// <summary>
/// The single definition of the rule for acting on another user and on their roles, in two layers.
/// Pure: it never queries, so callers resolve the caller's and the target's
/// <see cref="UserAuthority"/> once and load the role's permissions
/// (<see cref="RolePermissionPolicy.EffectiveForAuthority"/>) once.
/// <para>
/// The inner layer is what the user mutations in <c>AdminService</c> enforce:
/// <see cref="EvaluateHierarchy"/> (the caller's rank must be strictly above the target's, for every
/// user mutation, <c>admin_hierarchy_insufficient</c>), <see cref="EvaluateRoleRank"/> (a role to
/// assign or remove must rank strictly below the caller, <c>admin_role_assign_above_rank</c> or
/// <c>admin_role_remove_above_rank</c>) and <see cref="EvaluateEscalation"/> (the caller must hold
/// every permission the role grants, on assignment only, <c>admin_role_assign_escalation</c>).
/// </para>
/// <para>
/// The read layer (<see cref="Relate"/>, <see cref="EvaluateAssign"/>, <see cref="EvaluateRemove"/>)
/// adds what the endpoints and the other mutation checks refuse: the <c>users.assign_roles</c>
/// permission, acting on yourself, and the verified email a ranked role needs. It never logs. The
/// last-platform-operator guard on removal stays a mutation-only error, because a pre-check would
/// race the serializable guard.
/// </para>
/// <para>
/// Multitenancy seam: once roles are per tenant, the authorities passed in are the active tenant's,
/// and this rule needs no change.
/// </para>
/// </summary>
internal static class UserAssignmentAuthority
{
    /// <summary>
    /// Applies the hierarchy rule: the caller may act on the target only with a strictly higher rank.
    /// </summary>
    /// <param name="caller">The caller's resolved authority.</param>
    /// <param name="target">The target user's resolved authority.</param>
    /// <returns><see cref="UserAssignmentFailure.TargetNotOutranked"/>, or <c>null</c> when the caller outranks the target.</returns>
    public static UserAssignmentFailure? EvaluateHierarchy(UserAuthority caller, UserAuthority target)
        => caller.HierarchyRank > target.HierarchyRank ? null : UserAssignmentFailure.TargetNotOutranked;

    /// <summary>
    /// Applies the role rank rule: a role to assign or remove must rank strictly below the caller.
    /// </summary>
    /// <param name="caller">The caller's resolved authority.</param>
    /// <param name="roleRank">The role's rank.</param>
    /// <returns>The failed check, or <c>null</c> when the role ranks below the caller.</returns>
    public static UserAssignmentFailure? EvaluateRoleRank(UserAuthority caller, int roleRank)
    {
        if (caller.HierarchyRank < roleRank)
        {
            return UserAssignmentFailure.RankAboveCaller;
        }

        return caller.HierarchyRank == roleRank ? UserAssignmentFailure.RankEqualsCaller : null;
    }

    /// <summary>
    /// Applies the escalation rule: the caller must hold every permission the role grants. A
    /// platform-operator role requires the wildcard; a role granting nothing requires nothing.
    /// </summary>
    /// <param name="caller">The caller's resolved authority.</param>
    /// <param name="roleAuthorityPermissions">
    /// The permissions the role grants for authority decisions
    /// (<see cref="RolePermissionPolicy.EffectiveForAuthority"/>).
    /// </param>
    /// <returns><see cref="UserAssignmentFailure.PermissionsNotHeld"/>, or <c>null</c> when the caller holds them all.</returns>
    public static UserAssignmentFailure? EvaluateEscalation(UserAuthority caller,
        IReadOnlyCollection<string> roleAuthorityPermissions)
        => PermissionEvaluator.HoldsAll(caller.Permissions, roleAuthorityPermissions)
            ? null
            : UserAssignmentFailure.PermissionsNotHeld;

    /// <summary>
    /// Describes how the caller's rank compares with the target's.
    /// </summary>
    /// <param name="isSelf">Whether the target is the caller.</param>
    /// <param name="caller">The caller's resolved authority.</param>
    /// <param name="target">The target user's resolved authority.</param>
    /// <returns>The relation.</returns>
    public static UserHierarchyRelation Relate(bool isSelf, UserAuthority caller, UserAuthority target)
    {
        if (isSelf)
        {
            return UserHierarchyRelation.Self;
        }

        if (caller.HierarchyRank > target.HierarchyRank)
        {
            return UserHierarchyRelation.CallerOutranks;
        }

        return caller.HierarchyRank == target.HierarchyRank
            ? UserHierarchyRelation.SameRank
            : UserHierarchyRelation.TargetOutranks;
    }

    /// <summary>
    /// Decides whether the caller may remove a role the target holds, for the read model. Precedence:
    /// <c>users.assign_roles</c> not held, self, target not outranked, role rank at or above the caller.
    /// </summary>
    /// <param name="caller">The caller's resolved authority.</param>
    /// <param name="target">The target user's resolved authority.</param>
    /// <param name="isSelf">Whether the target is the caller.</param>
    /// <param name="roleRank">The role's rank.</param>
    /// <returns>Whether the caller may remove the role and the first reason they may not.</returns>
    public static RoleAssignmentDecision EvaluateRemove(UserAuthority caller, UserAuthority target, bool isSelf,
        int roleRank)
    {
        var lockReason = FindEndpointLock(caller, isSelf)
                         ?? ToLockReason(EvaluateHierarchy(caller, target) ?? EvaluateRoleRank(caller, roleRank));

        return new RoleAssignmentDecision(lockReason is null, lockReason, []);
    }

    /// <summary>
    /// Decides whether the caller may assign a role the target does not hold, for the read model.
    /// Precedence: <c>users.assign_roles</c> not held, self, target not outranked, role rank at or
    /// above the caller, permissions not held, then an unverified email for a role ranked above
    /// <c>0</c>.
    /// </summary>
    /// <param name="caller">The caller's resolved authority.</param>
    /// <param name="target">The target user's resolved authority.</param>
    /// <param name="isSelf">Whether the target is the caller.</param>
    /// <param name="roleRank">The role's rank.</param>
    /// <param name="roleAuthorityPermissions">
    /// The permissions the role grants for authority decisions
    /// (<see cref="RolePermissionPolicy.EffectiveForAuthority"/>).
    /// </param>
    /// <param name="targetEmailConfirmed">Whether the target user's email is verified.</param>
    /// <param name="listMissingPermissions">Whether to list the missing permissions of a permissions lock.</param>
    /// <returns>Whether the caller may assign the role, the first reason they may not and the missing permissions.</returns>
    public static RoleAssignmentDecision EvaluateAssign(UserAuthority caller, UserAuthority target, bool isSelf,
        int roleRank, IReadOnlyCollection<string> roleAuthorityPermissions, bool targetEmailConfirmed,
        bool listMissingPermissions)
    {
        var lockReason = FindEndpointLock(caller, isSelf)
                         ?? ToLockReason(EvaluateHierarchy(caller, target)
                                         ?? EvaluateRoleRank(caller, roleRank)
                                         ?? EvaluateEscalation(caller, roleAuthorityPermissions));

        // The same rule as AssignRoleAsync: any role carrying hierarchy authority needs a verified email
        if (lockReason is null && roleRank > 0 && !targetEmailConfirmed)
        {
            lockReason = RoleAssignmentLockReason.EmailNotVerified;
        }

        // The wildcard is never listed: a role that grants it is reported with the reason and an empty list
        IReadOnlyList<string> missingPermissions =
            listMissingPermissions && lockReason == RoleAssignmentLockReason.PermissionsNotHeld
                ? roleAuthorityPermissions
                    .Where(permission => permission != AppPermissions.Wildcard
                                         && !PermissionEvaluator.HoldsAll(caller.Permissions, [permission]))
                    .ToList()
                : [];

        return new RoleAssignmentDecision(lockReason is null, lockReason, missingPermissions);
    }

    /// <summary>
    /// The read-layer locks checked before the rule: the endpoints require <c>users.assign_roles</c>,
    /// and nobody acts on their own roles.
    /// </summary>
    private static RoleAssignmentLockReason? FindEndpointLock(UserAuthority caller, bool isSelf)
    {
        if (!PermissionEvaluator.HoldsAll(caller.Permissions, [AppPermissions.PlatformUsers.AssignRoles]))
        {
            return RoleAssignmentLockReason.AssignRolesNotHeld;
        }

        return isSelf ? RoleAssignmentLockReason.SelfAssignment : null;
    }

    /// <summary>
    /// Maps an inner-layer failure to its read-model reason. An unknown failure never reads as allowed.
    /// </summary>
    private static RoleAssignmentLockReason? ToLockReason(UserAssignmentFailure? failure) => failure switch
    {
        null => null,
        UserAssignmentFailure.TargetNotOutranked => RoleAssignmentLockReason.TargetNotOutranked,
        UserAssignmentFailure.RankAboveCaller => RoleAssignmentLockReason.RankAboveCaller,
        UserAssignmentFailure.RankEqualsCaller => RoleAssignmentLockReason.RankEqualsCaller,
        UserAssignmentFailure.PermissionsNotHeld => RoleAssignmentLockReason.PermissionsNotHeld,
        _ => RoleAssignmentLockReason.TargetNotOutranked
    };
}
