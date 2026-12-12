using System.Collections.Frozen;
using MyProject.Application.Identity.Constants;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// Decides which stored permission claims of a role are effective. Every reader of raw role claims
/// that feeds authority or the API applies <see cref="Effective"/>: <see cref="RoleAuthorityResolver"/>,
/// <c>RoleManagerExtensions</c> (role detail and role authority, the assign escalation guard) and the
/// <c>AdminService</c> role list. Writers (the seeder and set-permissions) are the only other raw
/// readers; <c>RoleClaimReaderTests</c> pins that list.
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
                                 && (scope == RoleScope.Platform || !PlatformScoped.Contains(permission)))
            .ToList();
}
