using System.Collections.Frozen;
using MyProject.Application.Identity.Constants;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// Decides which stored permission claims of a role are effective. Every reader of raw role claims
/// that feeds authority or the API applies <see cref="Effective"/>: <see cref="RoleAuthorityResolver"/>,
/// <c>RoleManagerExtensions</c> (role detail and role authority, the assign escalation check) and
/// <c>RoleCatalogReader</c> (the role list and the user role-assignment read model). Writers (the
/// seeder and set-permissions) are the only other raw readers; <c>RoleClaimReaderTests</c> pins that
/// list.
/// <para>
/// <see cref="EffectiveForAuthority"/> is the set an authority decision requires of a caller: the
/// wildcard for a platform-operator role, otherwise <see cref="Effective"/>. The read models
/// (<c>RoleCatalogReader</c> for the role list and the user role assignment,
/// <c>RoleManagementService.GetRoleDetailAsync</c>, through <see cref="RoleManageAuthority"/> and
/// <c>UserAssignmentAuthority</c>) and <c>RoleManagerExtensions.GetEffectivePermissionsAsync</c> (the
/// mutations and the assign escalation check) all use it, so the read models and the mutations
/// agree on what managing or assigning a role requires.
/// </para>
/// <para>
/// Deny by default: a stored value is effective only when it is a defined permission that the role's
/// scope allows. Platform-scope permissions are dropped on tenant-scope roles, and unknown values
/// (for example a permission removed in a later version) are inert. Decided by set membership, so
/// stored data never throws.
/// </para>
/// </summary>
internal static class RolePermissionPolicy
{
    private static readonly FrozenSet<string> Defined = AppPermissions.All.ToFrozenSet(StringComparer.Ordinal);

    private static readonly FrozenSet<string> PlatformScoped = AppPermissions.Platform.ToFrozenSet(StringComparer.Ordinal);

    // Legacy users.* grants operate on global accounts. New permissions must be reviewed
    // for workspace use even when the single-installation catalogue calls them tenant-scoped.
    // Only these grants can be carried across from legacy roles by workspace-cutover.sql.
    private static readonly string[] CutoverGrants =
    {
        AppPermissions.Roles.View,
        AppPermissions.Assistant.Use,
        AppPermissions.Assistant.History,
        AppPermissions.Assistant.PersonalKeys,
        AppPermissions.Assistant.Premium,
        AppPermissions.Assistant.Restricted
    };

    /// <summary>Delegation and workspace billing are opt-in and never imported from legacy roles.</summary>
    internal static readonly FrozenSet<string> WorkspaceGrants = CutoverGrants
        .Append(AppPermissions.Assistant.WorkspaceKeys)
        .Append(AppPermissions.WorkspaceMembers.Manage).ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Returns only defined, tenant-scoped grants explicitly enabled for workspaces.</summary>
    /// <param name="storedPermissions">Permission codes read from workspace roles.</param>
    /// <returns>Distinct grants with ordinal matching. Unknown codes and wildcards are inert.</returns>
    public static FrozenSet<string> EffectiveForWorkspace(IEnumerable<string?> storedPermissions)
        => Effective(RoleScope.Tenant, storedPermissions)
            .Where(WorkspaceGrants.Contains)
            .ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Returns the stored permission values that are effective for a role of the given scope, in
    /// stored order.
    /// </summary>
    /// <param name="scope">The role's scope.</param>
    /// <param name="storedPermissions">The role's stored permission claim values.</param>
    /// <returns>The effective subset of <paramref name="storedPermissions"/>.</returns>
    public static IReadOnlyList<string> Effective(RoleScope scope, IEnumerable<string?> storedPermissions)
        => storedPermissions
            .OfType<string>()
            .Where(permission => Defined.Contains(permission)
                                 && scope switch
                                 {
                                     RoleScope.Platform => PlatformScoped.Contains(permission),
                                     RoleScope.Tenant => !PlatformScoped.Contains(permission),
                                     _ => false
                                 })
            .ToList();

    /// <summary>
    /// Returns the permissions a role effectively grants for authority decisions: exactly
    /// <c>{ <see cref="AppPermissions.Wildcard"/> }</c> for a platform-operator role
    /// (<see cref="RoleAuthorityRules.IsPlatformOperatorRole"/>), whose stored claims are ignored,
    /// otherwise <see cref="Effective"/>.
    /// </summary>
    /// <param name="scope">The role's scope.</param>
    /// <param name="grantsAllPermissions">The role's grants-all flag.</param>
    /// <param name="storedPermissions">The role's stored (or already effective) permission values.</param>
    /// <returns>The permissions a caller must hold to manage or assign the role.</returns>
    public static IReadOnlyList<string> EffectiveForAuthority(RoleScope scope, bool grantsAllPermissions,
        IEnumerable<string?> storedPermissions)
        => RoleAuthorityRules.IsPlatformOperatorRole(scope, grantsAllPermissions)
            ? [AppPermissions.Wildcard]
            : Effective(scope, storedPermissions);
}
