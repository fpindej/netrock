namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// Why the caller cannot assign a role to a user, or remove it from them. Serialized by name. The
/// reasons are checked in declaration order and the first one that applies is reported.
/// <see cref="PermissionsNotHeld"/> and <see cref="EmailNotVerified"/> apply to an assignment only.
/// <see cref="AssignRolesNotHeld"/> and <see cref="SelfAssignment"/> are reported by the read model
/// only: the endpoints refuse a caller without <c>platform.users.assign_roles</c> before the rules run, and
/// acting on yourself fails the hierarchy check (or, for a removal, the self-removal check).
/// <para>
/// Open set: a later version may add values. Every property that carries this enum documents that
/// a client must treat a value it does not know as locked.
/// </para>
/// </summary>
public enum RoleAssignmentLockReason
{
    /// <summary>The caller does not hold the <c>platform.users.assign_roles</c> permission.</summary>
    AssignRolesNotHeld,

    /// <summary>The target is the caller; nobody assigns or removes their own roles.</summary>
    SelfAssignment,

    /// <summary>The caller's rank is not strictly above the target user's rank.</summary>
    TargetNotOutranked,

    /// <summary>The role's rank is above the caller's rank.</summary>
    RankAboveCaller,

    /// <summary>The role's rank equals the caller's rank; assigning or removing a role needs a strictly higher one.</summary>
    RankEqualsCaller,

    /// <summary>The role grants at least one permission the caller does not hold.</summary>
    PermissionsNotHeld,

    /// <summary>The role has a rank above <c>0</c> and the target user's email is not verified.</summary>
    EmailNotVerified
}
