namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// Why the caller cannot move a role to a place. Serialized by name. The reasons are checked in
/// declaration order and the first one that applies is reported.
/// <see cref="RolesManageNotHeld"/> is reported by the read model only: the move endpoint refuses a
/// caller without <c>roles.manage</c> before the rules run. <see cref="SystemRoleFixed"/>,
/// <see cref="RankAtOrAboveCaller"/> and <see cref="PermissionsNotHeld"/> describe the moved role,
/// so every place of that role carries them; the later reasons describe the place.
/// <para>
/// Open set: a later version may add values. Every property that carries this enum documents that
/// a client must treat a value it does not know as locked.
/// </para>
/// </summary>
public enum RolePlacementLockReason
{
    /// <summary>The caller does not hold the <c>roles.manage</c> permission.</summary>
    RolesManageNotHeld,

    /// <summary>The role is a system role (or a platform role), whose rank is fixed.</summary>
    SystemRoleFixed,

    /// <summary>The role's rank is at or above the caller's rank.</summary>
    RankAtOrAboveCaller,

    /// <summary>The role grants at least one permission the caller does not hold.</summary>
    PermissionsNotHeld,

    /// <summary>The place is where the role already is; moving there changes nothing.</summary>
    CurrentPosition,

    /// <summary>The place is at or above the caller's own rank (or above every rank a tenant role may hold).</summary>
    AtOrAboveCallerRank,

    /// <summary>
    /// The move places the role above its current level while a user holding it has no verified
    /// email. Moving a role out of a tie to a new level above its partner counts as a raise even when
    /// its rank number stays the same, because its holders then outrank the partner's.
    /// </summary>
    HoldersNotVerified,

    /// <summary>
    /// No rank is free at the place, and the roles around it cannot be spaced out: a role in the way
    /// is fixed (a system or platform role, a role at rank 0, a role the caller cannot manage, or one
    /// at or above the caller), spacing out upward would raise a role with an unverified holder, or
    /// too many roles would move.
    /// </summary>
    NoRoom
}
