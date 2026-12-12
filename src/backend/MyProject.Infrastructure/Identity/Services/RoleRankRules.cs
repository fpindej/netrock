using MyProject.Application.Identity.Constants;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// The single definition of the rank range a tenant-scope role may store: at least <c>0</c> and
/// strictly below every platform-scope role's rank, so no tenant role can ever manage a platform
/// operator. Used by the role API when a custom role's rank is set (<c>RoleManagementService</c>
/// <c>FindRankViolation</c>), by the role read models that report the ranks a caller may set
/// (<see cref="MaxSettableRank(int)"/>: the role detail's <c>rankRange</c> and the caller's
/// <c>newRoleRankRange</c>) and by the startup check that refuses to run while a stored tenant role
/// is out of range (<c>ApplicationBuilderExtensions.SeedRolesAsync</c>).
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

    /// <summary>
    /// The highest rank a caller may give a custom role, against <see cref="TenantRankCeiling"/>.
    /// </summary>
    /// <param name="callerRank">The caller's hierarchy rank.</param>
    /// <returns>See <see cref="MaxSettableRank(int, int)"/>.</returns>
    public static (int Max, bool LimitedByCeiling)? MaxSettableRank(int callerRank)
        => MaxSettableRank(callerRank, TenantRankCeiling);

    /// <summary>
    /// The highest rank a caller may give a custom role: one below the lower of the caller's rank
    /// and the ceiling, the bound <c>RoleManagementService.FindRankViolation</c> enforces with its
    /// two separate checks. The lowest settable rank is always <c>0</c>.
    /// </summary>
    /// <param name="callerRank">The caller's hierarchy rank.</param>
    /// <param name="ceiling">The exclusive upper bound of a tenant role's rank.</param>
    /// <returns>
    /// The highest settable rank and whether the ceiling (rather than the caller's rank) sets it, or
    /// <c>null</c> when no rank, not even <c>0</c>, is below both bounds.
    /// </returns>
    public static (int Max, bool LimitedByCeiling)? MaxSettableRank(int callerRank, int ceiling)
    {
        var max = Math.Min(callerRank, ceiling) - 1;
        return max < 0 ? null : (max, ceiling <= callerRank);
    }

    /// <summary>
    /// The ceiling as an API value: <c>null</c> when no platform role is defined
    /// (<see cref="int.MaxValue"/>), so clients never see the sentinel.
    /// </summary>
    /// <param name="ceiling">The ceiling, usually <see cref="TenantRankCeiling"/>.</param>
    /// <returns>The ceiling, or <c>null</c> when it is unbounded.</returns>
    public static int? CeilingOrNull(int ceiling)
        => ceiling == int.MaxValue ? null : ceiling;
}
