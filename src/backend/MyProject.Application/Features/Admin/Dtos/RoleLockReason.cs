namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// Why the caller cannot manage a role (rename, re-rank, delete or change its permissions).
/// Serialized by name. The reasons are checked in declaration order and the first one that
/// applies is reported, matching the order the role authority rule checks them.
/// <see cref="RolesManageNotHeld"/> is reported only when every rule check passes, although the
/// mutation endpoints refuse a caller without <c>platform.roles.manage</c> before the rule runs.
/// <para>
/// Open set: a later version may add values. Every property that carries this enum documents that
/// a client must treat a value it does not know as locked.
/// </para>
/// </summary>
public enum RoleLockReason
{
    /// <summary>The role's rank is above the caller's rank.</summary>
    RankAboveCaller,

    /// <summary>The role's rank equals the caller's rank; managing a role needs a strictly higher rank.</summary>
    RankEqualsCaller,

    /// <summary>The role grants at least one permission the caller does not hold.</summary>
    PermissionsNotHeld,

    /// <summary>
    /// The caller passes the role authority rule but does not hold the <c>platform.roles.manage</c>
    /// permission that every role mutation endpoint requires.
    /// </summary>
    RolesManageNotHeld
}
