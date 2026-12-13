using System.Security.Claims;
using MyProject.Application.Identity.Constants;

namespace MyProject.Application.Identity;

/// <summary>
/// The single decision point for permission checks. A permission is granted when the subject
/// holds either the exact permission or the <see cref="AppPermissions.Wildcard"/> value, which
/// only a platform operator role grants. There are no role-name special cases anywhere in
/// authorization.
/// <para>
/// Callers: <see cref="HasPermission"/> backs the <c>[RequirePermission]</c> authorization handler
/// and <see cref="IUserContext.HasPermission"/>; <see cref="HoldsAll"/> backs the permission
/// escalation guard, the role management authority rule, the user assignment rule and the user
/// role-assignment read model. The permissions a user holds are
/// resolved from their roles per tenant scope by <c>IRoleAuthorityResolver</c> (Infrastructure):
/// the access token carries that set for <see cref="HasPermission"/>, and the callers of
/// <see cref="HoldsAll"/> pass it in directly.
/// </para>
/// <para>
/// Multitenancy seam: this stays the single decision point. Once the resolver filters roles by the
/// active tenant, the evaluator decides on that tenant's permissions with no change here or at its
/// callers. Today the wildcard covers every permission; with tenants, a platform operator needs an
/// explicit, audited "acting in tenant X" elevation before the wildcard applies inside a tenant.
/// That elevation belongs here, never in individual services. The same elevation for platform ranks
/// and for the tenant-scope permissions of other platform roles belongs in the resolver, because
/// those permissions reach this class merged with every other grant.
/// </para>
/// </summary>
public static class PermissionEvaluator
{
    /// <summary>
    /// Determines whether the principal holds the given permission, either directly
    /// or via the wildcard claim. Comparison is ordinal.
    /// </summary>
    /// <param name="principal">The claims principal, or <c>null</c> when unauthenticated.</param>
    /// <param name="permission">The permission claim value to check.</param>
    /// <returns><c>true</c> when the permission is granted; otherwise <c>false</c>.</returns>
    public static bool HasPermission(ClaimsPrincipal? principal, string permission)
    {
        if (principal is null)
        {
            return false;
        }

        return principal.Claims.Any(c =>
            string.Equals(c.Type, AppPermissions.ClaimType, StringComparison.Ordinal)
            && (string.Equals(c.Value, permission, StringComparison.Ordinal)
                || string.Equals(c.Value, AppPermissions.Wildcard, StringComparison.Ordinal)));
    }

    /// <summary>
    /// Determines whether the held permission set covers every required permission.
    /// A held set containing the wildcard covers everything. Comparison is ordinal.
    /// </summary>
    /// <param name="held">The permission values the subject holds.</param>
    /// <param name="required">The permission values that must all be covered.</param>
    /// <returns><c>true</c> when every required permission is held; otherwise <c>false</c>.</returns>
    public static bool HoldsAll(IReadOnlyCollection<string> held, IEnumerable<string> required)
    {
        var heldSet = held.ToHashSet(StringComparer.Ordinal);

        if (heldSet.Contains(AppPermissions.Wildcard))
        {
            return true;
        }

        return required.All(heldSet.Contains);
    }
}
