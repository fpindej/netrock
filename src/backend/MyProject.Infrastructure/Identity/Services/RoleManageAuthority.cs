using System.Collections.Frozen;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Authentication.Models;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// Why the role authority rule refuses a caller, in the order the rule checks it.
/// </summary>
internal enum RoleAuthorityFailure
{
    /// <summary>The role's rank is above the caller's rank.</summary>
    RankAboveCaller,

    /// <summary>The role's rank equals the caller's rank.</summary>
    RankEqualsCaller,

    /// <summary>The role grants a permission the caller does not hold.</summary>
    PermissionsNotHeld
}

/// <summary>
/// What a caller may do with one role, as the role list and the role detail report it.
/// </summary>
/// <param name="CanManage">Whether the caller may rename, re-rank, delete or change the permissions of the role.</param>
/// <param name="CanEditDescription">Whether the caller may edit the role's description.</param>
/// <param name="HeldByCaller">Whether the caller holds the role.</param>
/// <param name="LockReason">The first reason the caller cannot manage the role, or <c>null</c> when they can.</param>
/// <param name="MissingPermissions">
/// The platform permissions the role grants that the caller does not hold, by name (never the
/// wildcard). Empty unless <paramref name="LockReason"/> is <see cref="RoleLockReason.PermissionsNotHeld"/>.
/// </param>
internal sealed record RoleManageDecision(
    bool CanManage,
    bool CanEditDescription,
    bool HeldByCaller,
    RoleLockReason? LockReason,
    IReadOnlyList<string> MissingPermissions);

/// <summary>
/// The single definition of the platform role authority rule, in two layers. Pure: it never
/// queries, so callers resolve the caller's platform <see cref="UserAuthority"/> once
/// (<c>IRoleAuthorityResolver.ResolvePlatformAsync</c>) and load the role's permissions
/// (<see cref="RolePermissionPolicy.EffectiveForAuthority"/>) once.
/// <para>
/// <see cref="EvaluateAuthority"/> is the rule the role mutations enforce (through
/// <c>RoleManagementService.CheckManageAuthority</c>): the caller's rank must be strictly above the
/// role's rank, then the caller must hold every permission the role requires
/// (<see cref="RequiredPermissions"/>).
/// </para>
/// <para>
/// <see cref="Evaluate"/> is the read layer behind the role list and the role detail. It adds the
/// <see cref="AppPermissions.PlatformRoles.Manage"/> permission that every role mutation endpoint
/// requires, the description-only exemption for a held role, and the missing permissions. It never
/// logs: only a refused mutation is worth a warning.
/// </para>
/// <para>
/// Platform only: what a role requires is counted in platform permissions by name, and a value outside
/// the platform catalog grants nothing on a platform request, so it is never required. Fail closed for
/// a platform-operator role: it requires the wildcard, which no caller resolved by name ever holds,
/// because the role grants more than every named platform permission (operator status, and every
/// permission added later). Such a role is never manageable through the API, whatever the caller's
/// rank or grants; only a description-only edit of a held role stays open.
/// </para>
/// </summary>
internal static class RoleManageAuthority
{
    private static readonly FrozenSet<string> PlatformPermissions =
        AppPermissions.Platform.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// What a caller must hold to manage a role: exactly the wildcard when the role grants it (a
    /// platform-operator role, see the class remarks), otherwise the role's effective permissions that
    /// are platform-scope, in catalog order. Values outside the platform catalog are dropped.
    /// </summary>
    /// <param name="roleEffectivePermissions">
    /// The permissions the role grants for authority decisions
    /// (<see cref="RolePermissionPolicy.EffectiveForAuthority"/>).
    /// </param>
    /// <returns>The wildcard alone, or the distinct platform permissions the role requires of a caller.</returns>
    public static IReadOnlyList<string> RequiredPermissions(IReadOnlyCollection<string> roleEffectivePermissions)
    {
        if (roleEffectivePermissions.Contains(AppPermissions.Wildcard, StringComparer.Ordinal))
        {
            return [AppPermissions.Wildcard];
        }

        var granted = roleEffectivePermissions.ToHashSet(StringComparer.Ordinal);
        return AppPermissions.Platform.Where(granted.Contains).ToList();
    }

    /// <summary>
    /// Whether a permission can be granted to, or reported on, a platform role.
    /// </summary>
    /// <param name="permission">The permission value.</param>
    /// <returns><c>true</c> for a defined platform-scope permission.</returns>
    public static bool IsPlatformPermission(string permission)
        => PlatformPermissions.Contains(permission);

    /// <summary>
    /// Whether the caller is assigned the role, matched by role id. A held role is exempt from the
    /// authority rule for a description-only edit.
    /// </summary>
    /// <param name="caller">The caller's resolved authority.</param>
    /// <param name="role">The role to check.</param>
    /// <returns><c>true</c> when the caller holds the role.</returns>
    public static bool HoldsRole(UserAuthority caller, ApplicationRole role)
        => caller.RoleIds.Contains(role.Id);

    /// <summary>
    /// Applies the role authority rule.
    /// </summary>
    /// <param name="caller">The caller's resolved authority.</param>
    /// <param name="role">The role to manage.</param>
    /// <param name="roleEffectivePermissions">
    /// The permissions the role grants for authority decisions
    /// (<see cref="RolePermissionPolicy.EffectiveForAuthority"/>).
    /// </param>
    /// <returns>The first failed check, or <c>null</c> when the caller has authority over the role.</returns>
    public static RoleAuthorityFailure? EvaluateAuthority(UserAuthority caller, ApplicationRole role,
        IReadOnlyCollection<string> roleEffectivePermissions)
    {
        if (caller.HierarchyRank < role.Rank)
        {
            return RoleAuthorityFailure.RankAboveCaller;
        }

        if (caller.HierarchyRank == role.Rank)
        {
            return RoleAuthorityFailure.RankEqualsCaller;
        }

        return PermissionEvaluator.HoldsAll(caller.Permissions, RequiredPermissions(roleEffectivePermissions))
            ? null
            : RoleAuthorityFailure.PermissionsNotHeld;
    }

    /// <summary>
    /// Decides what the caller may do with the role, for the read models.
    /// </summary>
    /// <param name="caller">The caller's resolved authority.</param>
    /// <param name="role">The role to describe.</param>
    /// <param name="roleEffectivePermissions">
    /// The permissions the role grants for authority decisions
    /// (<see cref="RolePermissionPolicy.EffectiveForAuthority"/>).
    /// </param>
    /// <returns>The caller's flags and the first reason they cannot manage the role.</returns>
    public static RoleManageDecision Evaluate(UserAuthority caller, ApplicationRole role,
        IReadOnlyCollection<string> roleEffectivePermissions)
    {
        var holdsRolesManage = PermissionEvaluator.HoldsAll(caller.Permissions, [AppPermissions.PlatformRoles.Manage]);
        var heldByCaller = HoldsRole(caller, role);

        var lockReason = EvaluateAuthority(caller, role, roleEffectivePermissions) switch
        {
            null => holdsRolesManage ? (RoleLockReason?)null : RoleLockReason.RolesManageNotHeld,
            RoleAuthorityFailure.RankAboveCaller => RoleLockReason.RankAboveCaller,
            RoleAuthorityFailure.RankEqualsCaller => RoleLockReason.RankEqualsCaller,
            RoleAuthorityFailure.PermissionsNotHeld => RoleLockReason.PermissionsNotHeld,
            // An unknown failure never reads as manageable
            _ => RoleLockReason.RankAboveCaller
        };

        // Listed only for an unheld-permission lock, because it explains that lock; the role's full
        // permission set is already in its permissions. The wildcard is never listed: an operator
        // role is reported with the reason and an empty list.
        IReadOnlyList<string> missingPermissions = lockReason == RoleLockReason.PermissionsNotHeld
            ? RequiredPermissions(roleEffectivePermissions)
                .Where(permission => permission != AppPermissions.Wildcard
                                     && !PermissionEvaluator.HoldsAll(caller.Permissions, [permission]))
                .ToList()
            : [];

        var canManage = lockReason is null;

        return new RoleManageDecision(
            canManage,
            holdsRolesManage && (canManage || heldByCaller),
            heldByCaller,
            lockReason,
            missingPermissions);
    }
}
