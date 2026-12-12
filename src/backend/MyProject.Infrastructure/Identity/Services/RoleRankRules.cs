using MyProject.Application.Identity.Constants;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// The single definition of the rank range a tenant-scope role may store: at least <c>0</c> and
/// strictly below every platform-scope role's rank, so no tenant role can ever manage a platform
/// operator. Used by the role API when a custom role's rank is set (<c>RoleManagementService</c>)
/// and by the startup check that refuses to run while a stored tenant role is out of range
/// (<c>ApplicationBuilderExtensions.SeedRolesAsync</c>).
/// <para>
/// The ceiling derives from the platform-scope <see cref="AppRoles.Definitions"/>: the API never
/// creates a platform role (custom roles are always tenant-scope) and the seeder converges every
/// built-in role's stored rank to its definition, so the definitions are the stored platform ranks.
/// A stored platform-scope row outside the definitions (a manual edit) does not lower the ceiling.
/// </para>
/// </summary>
internal static class RoleRankRules
{
    /// <summary>
    /// The exclusive upper bound of a tenant-scope role's rank: the lowest rank among the
    /// platform-scope definitions, or <see cref="int.MaxValue"/> when none is defined.
    /// </summary>
    public static int TenantRankCeiling { get; } = AppRoles.Definitions
        .Where(d => d.Scope == RoleScope.Platform)
        .Select(d => d.Rank)
        .DefaultIfEmpty(int.MaxValue)
        .Min();

    /// <summary>
    /// Whether a tenant-scope role may store the given rank.
    /// </summary>
    /// <param name="rank">The rank to check.</param>
    /// <returns><c>true</c> when the rank is at least <c>0</c> and below <see cref="TenantRankCeiling"/>.</returns>
    public static bool IsValidTenantRank(int rank)
        => rank >= 0 && rank < TenantRankCeiling;
}
