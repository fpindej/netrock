using MyProject.Infrastructure.Identity.Services;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// The pure rank bounds behind the role read models. The two error codes that enforce the same
/// bounds on create and update (<c>roles_rank_out_of_range</c>, <c>roles_rank_insufficient</c>) are
/// pinned in <see cref="RoleManagementServiceTests"/> and <see cref="RoleAuthorityParityTests"/>.
/// </summary>
public class RoleRankRulesTests
{
    [Fact]
    public void TenantRankCeiling_IsTheLowestPlatformDefinitionRank()
    {
        Assert.Equal(300, RoleRankRules.TenantRankCeiling);
    }

    [Theory]
    // Below the ceiling: the caller's own rank bounds the range
    [InlineData(200, 300, 199, false)]
    [InlineData(150, 300, 149, false)]
    [InlineData(1, 300, 0, false)]
    // At or above the ceiling: the ceiling bounds it
    [InlineData(300, 300, 299, true)]
    [InlineData(400, 300, 299, true)]
    // No ceiling defined
    [InlineData(200, int.MaxValue, 199, false)]
    public void MaxSettableRank_IsOneBelowTheLowerBound(int callerRank, int ceiling, int expectedMax,
        bool expectedLimitedByCeiling)
    {
        var range = RoleRankRules.MaxSettableRank(callerRank, ceiling);

        Assert.Equal((expectedMax, expectedLimitedByCeiling), range);
    }

    [Theory]
    [InlineData(0, 300)]
    [InlineData(5, 0)]
    [InlineData(0, int.MaxValue)]
    public void MaxSettableRank_NoRankBelowBothBounds_IsNull(int callerRank, int ceiling)
    {
        Assert.Null(RoleRankRules.MaxSettableRank(callerRank, ceiling));
    }

    [Fact]
    public void MaxSettableRank_WithoutCeiling_UsesTheTenantRankCeiling()
    {
        Assert.Equal(RoleRankRules.MaxSettableRank(300, RoleRankRules.TenantRankCeiling),
            RoleRankRules.MaxSettableRank(300));
    }

    [Fact]
    public void CeilingOrNull_HidesTheUnboundedSentinel()
    {
        Assert.Null(RoleRankRules.CeilingOrNull(int.MaxValue));
        Assert.Equal(300, RoleRankRules.CeilingOrNull(300));
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(299, true)]
    [InlineData(300, false)]
    public void IsValidTenantRank_MatchesTheRange(int rank, bool expected)
    {
        Assert.Equal(expected, RoleRankRules.IsValidTenantRank(rank));
    }

    [Theory]
    [InlineData(200, -1, "OutOfRange")]
    [InlineData(400, 300, "OutOfRange")]
    [InlineData(200, 200, "AtOrAboveCaller")]
    [InlineData(200, 250, "AtOrAboveCaller")]
    [InlineData(0, 0, "AtOrAboveCaller")]
    [InlineData(200, 199, null)]
    [InlineData(200, 0, null)]
    [InlineData(400, 299, null)]
    public void FindViolation_ChecksTheRangeThenTheCallerRank(int callerRank, int rank, string? expected)
    {
        Assert.Equal(expected, RoleRankRules.FindViolation(callerRank, rank)?.ToString());
    }

    [Fact]
    public void FindViolation_WithAnUnboundedCeiling_AllowsEveryRankBelowTheCaller()
    {
        Assert.Null(RoleRankRules.FindViolation(int.MaxValue, int.MaxValue - 1, int.MaxValue));
        Assert.Equal(RoleRankViolation.OutOfRange, RoleRankRules.FindViolation(int.MaxValue, int.MaxValue, int.MaxValue));
    }

    [Theory]
    [InlineData(0, 150, true)]
    [InlineData(100, 150, true)]
    [InlineData(150, 150, false)]
    [InlineData(150, 100, false)]
    [InlineData(150, 0, false)]
    [InlineData(0, 0, false)]
    public void RaiseRequiresVerifiedHolders_OnlyForARaiseAboveZero(int currentRank, int newRank, bool expected)
    {
        Assert.Equal(expected, RoleRankRules.RaiseRequiresVerifiedHolders(currentRank, newRank));
    }
}
