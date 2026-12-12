using Microsoft.AspNetCore.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Identity.Services;

namespace MyProject.Infrastructure.Features.Authentication.Models;

/// <summary>
/// Application-specific Identity role with <see cref="Guid"/> as the key type.
/// <para>
/// Multitenancy seam: <see cref="Scope"/> already separates the platform roles, which stay global,
/// from the tenant roles. Once tenants exist, tenant roles are assigned on tenant memberships, and
/// <see cref="IRoleAuthorityResolver"/>, the only place that resolves authority from a user's roles,
/// filters them by tenant. Readers that only show role assignments, such as the roles in admin user
/// responses and the role holder counts, must filter them by tenant too.
/// </para>
/// </summary>
public class ApplicationRole : IdentityRole<Guid>
{
    /// <summary>
    /// An optional human-readable description of the role's purpose.
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Whether the role is a built-in system role that cannot be renamed or deleted.
    /// </summary>
    public bool IsSystem { get; set; }

    /// <summary>
    /// The hierarchy rank. Higher rank means more authority. This stored value is the only rank any
    /// authority check reads. The seeder converges the built-in roles to their
    /// <see cref="AppRoles.Definitions"/> rank; a custom role starts at 0 and may be given a rank
    /// through the role API, which keeps it below the caller's rank and below every platform role's
    /// rank (<see cref="RoleRankRules"/>, also enforced at startup).
    /// </summary>
    public int Rank { get; set; }

    /// <summary>
    /// The role's authority scope. Custom roles are always <see cref="RoleScope.Tenant"/> (the
    /// default); the seeder sets and converges the scope of the built-in roles from
    /// <see cref="AppRoles.Definitions"/>. Platform-scope permission claims are inert on a
    /// tenant-scope role.
    /// </summary>
    public RoleScope Scope { get; set; }

    /// <summary>
    /// Whether the role implicitly grants every permission. Only effective on a platform-scope role
    /// (see <see cref="RoleAuthorityRules.IsPlatformOperatorRole"/>): such a role receives a single
    /// wildcard permission claim in the JWT and its permission list cannot be edited. On a
    /// tenant-scope role the flag grants nothing, and startup aborts while such a row exists.
    /// </summary>
    public bool GrantsAllPermissions { get; set; }
}
