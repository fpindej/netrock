using Microsoft.AspNetCore.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Identity.Services;

namespace MyProject.Infrastructure.Features.Authentication.Models;

/// <summary>
/// Application-specific Identity role with <see cref="Guid"/> as the key type.
/// <para>
/// Only platform roles participate in global administration. Older installation roles can remain
/// in Identity for upgrade review. Workspace grants are stored separately on memberships.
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
    /// through the role API, which keeps it below the caller's rank and below the operator's
    /// rank (<see cref="RoleRankRules"/>, also enforced at startup).
    /// </summary>
    public int Rank { get; set; }

    /// <summary>
    /// New administrative roles explicitly select platform scope. Historical roles default to
    /// tenant scope. The seeder converges the scope of the built-in roles from
    /// <see cref="AppRoles.Definitions"/>. Platform-scope permission claims are inert on a
    /// tenant-scope role.
    /// </summary>
    public RoleScope Scope { get; set; }

    /// <summary>
    /// Whether the role implicitly grants every permission. Only effective on a platform-scope role
    /// (see <see cref="RoleAuthorityRules.IsPlatformOperatorRole"/>): such a role grants the named
    /// platform permissions and its permission list cannot be edited. On a
    /// tenant-scope role the flag grants nothing, and startup aborts while such a row exists.
    /// </summary>
    public bool GrantsAllPermissions { get; set; }
}
