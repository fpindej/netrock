using MyProject.Application.Identity.Constants;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// Why a caller may not give a custom role a rank (<see cref="RoleRankRules.FindViolation(int, int, int)"/>).
/// </summary>
internal enum RoleRankViolation
{
    /// <summary>The rank is negative or not below <see cref="RoleRankRules.TenantRankCeiling"/>.</summary>
    OutOfRange,

    /// <summary>The rank is at or above the caller's rank, so the caller would lose authority over the role.</summary>
    AtOrAboveCaller
}

/// <summary>
/// The single definition of the rank range a tenant-scope role may store: at least <c>0</c> and
/// strictly below every platform-scope role's rank, so no tenant role can ever manage a platform
/// operator. Used by the role API when a custom role's rank is set (<see cref="FindViolation(int, int, int)"/> and
/// <see cref="RaiseRequiresVerifiedHolders"/>, behind <c>RoleManagementService</c> create, update and
/// <see cref="RolePlacementCalculator"/>), by the role read models that report the ranks a caller may set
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
        => IsValidTenantRank(rank, TenantRankCeiling);

    /// <summary>
    /// <see cref="IsValidTenantRank(int)"/> against an explicit ceiling.
    /// </summary>
    /// <param name="rank">The rank to check.</param>
    /// <param name="ceiling">The exclusive upper bound of a tenant role's rank.</param>
    /// <returns><c>true</c> when the rank is at least <c>0</c> and below <paramref name="ceiling"/>.</returns>
    private static bool IsValidTenantRank(int rank, int ceiling)
        => rank >= 0 && rank < ceiling;

    /// <summary>
    /// The rule for a rank a caller gives a custom role: valid for a tenant role
    /// (<see cref="IsValidTenantRank(int)"/>) and strictly below the caller's rank, so the caller keeps
    /// authority over the role.
    /// </summary>
    /// <param name="callerRank">The caller's hierarchy rank.</param>
    /// <param name="rank">The rank to set.</param>
    /// <returns>The first violated rule, or <c>null</c> when the caller may set the rank.</returns>
    public static RoleRankViolation? FindViolation(int callerRank, int rank)
        => FindViolation(callerRank, rank, TenantRankCeiling);

    /// <summary>
    /// <see cref="FindViolation(int, int)"/> against an explicit ceiling.
    /// </summary>
    /// <param name="callerRank">The caller's hierarchy rank.</param>
    /// <param name="rank">The rank to set.</param>
    /// <param name="ceiling">The exclusive upper bound of a tenant role's rank.</param>
    /// <returns>The first violated rule, or <c>null</c> when the caller may set the rank.</returns>
    public static RoleRankViolation? FindViolation(int callerRank, int rank, int ceiling)
    {
        if (!IsValidTenantRank(rank, ceiling))
        {
            return RoleRankViolation.OutOfRange;
        }

        return rank >= callerRank ? RoleRankViolation.AtOrAboveCaller : null;
    }

    /// <summary>
    /// Whether moving a role from <paramref name="currentRank"/> to <paramref name="newRank"/> hands
    /// its holders more hierarchy authority, which needs every holder's email verified (the rule role
    /// assignment applies to a ranked role): the new rank is above <c>0</c> and above the current one.
    /// </summary>
    /// <param name="currentRank">The role's stored rank.</param>
    /// <param name="newRank">The rank the role is to get.</param>
    /// <returns><c>true</c> when every holder must have a verified email.</returns>
    public static bool RaiseRequiresVerifiedHolders(int currentRank, int newRank)
        => newRank > 0 && newRank > currentRank;

    /// <summary>
    /// The highest rank a caller may give a custom role, against <see cref="TenantRankCeiling"/>.
    /// </summary>
    /// <param name="callerRank">The caller's hierarchy rank.</param>
    /// <returns>See <see cref="MaxSettableRank(int, int)"/>.</returns>
    public static (int Max, bool LimitedByCeiling)? MaxSettableRank(int callerRank)
        => MaxSettableRank(callerRank, TenantRankCeiling);

    /// <summary>
    /// The highest rank a caller may give a custom role: one below the lower of the caller's rank
    /// and the ceiling, the bound <see cref="FindViolation(int, int, int)"/> enforces with its two separate checks.
    /// The lowest settable rank is always <c>0</c>.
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
