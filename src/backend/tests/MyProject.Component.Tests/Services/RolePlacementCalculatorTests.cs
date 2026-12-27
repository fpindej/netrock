using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Identity.Services;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// The pure placement rule behind <c>GET /api/v1/admin/roles/{id}/placements</c> and
/// <c>PUT /api/v1/admin/roles/{id}/position</c>. The service, audit, concurrency and the read model's
/// agreement with the endpoint are pinned in <see cref="RolePlacementServiceTests"/> and
/// <see cref="RolePlacementParityTests"/>.
/// <para>
/// Only platform-scope roles take part. Fixed levels are custom platform roles the caller cannot
/// manage (<see cref="Fixed"/>) and system roles, which all anchor places; a tenant-scope role is
/// legacy data the calculator ignores.
/// </para>
/// </summary>
public class RolePlacementCalculatorTests
{
    private const int Ceiling = 300;

    #region Gaps, levels and the current place

    [Fact]
    public void GapWithRoom_TakesTheMidpoint_AndBothSpellingsAgree()
    {
        var (admin, user, moved) = (Fixed("Admin", 200), Fixed("User", 100), Custom("Auditor", 0));
        var context = Context(200, admin, user, moved);

        var below = Evaluate(context, moved, admin, RolePlacement.Below);
        var above = Evaluate(context, moved, user, RolePlacement.Above);

        AssertPlaced(below, 150);
        AssertSameOutcome(below, above);
    }

    [Fact]
    public void SameAs_JoinsTheAnchorsLevel_EvenAFixedOne()
    {
        var (admin, user, moved) = (Fixed("Admin", 200), Fixed("User", 100), Custom("Auditor", 0));
        var context = Context(200, admin, user, moved);

        AssertPlaced(Evaluate(context, moved, user, RolePlacement.SameAs), 100);
    }

    [Fact]
    public void Tie_SameAsThePartner_IsTheCurrentPlace_AndEitherGapMovesOutOfTheTie()
    {
        var (admin, user) = (Fixed("Admin", 200), Fixed("User", 100));
        var (moved, partner) = (Custom("Support", 150), Custom("Helpdesk", 150));
        var context = Context(200, admin, user, moved, partner);

        var same = Evaluate(context, moved, partner, RolePlacement.SameAs);
        Assert.Null(same.Failure);
        Assert.True(same.IsCurrent);
        Assert.False(Moves(same));
        Assert.Equal(150, same.Rank);

        AssertPlaced(Evaluate(context, moved, partner, RolePlacement.Above), 175);
        AssertPlaced(Evaluate(context, moved, partner, RolePlacement.Below), 125);
    }

    [Fact]
    public void Tie_SplitByLoweringThePartner_KeepsTheMovedRolesRank_AndCountsAsARaise()
    {
        var (pinned, moved, partner, floor) =
            (Fixed("Pinned", 102), Custom("Support", 101), Custom("Helpdesk", 101), Custom("Base", 50));
        var context = Context(200, pinned, moved, partner, floor);

        var outcome = Evaluate(context, moved, partner, RolePlacement.Above);

        // A successful move whose own rank does not change: only the partner moves down
        AssertPlaced(outcome, 101);
        Assert.Equal([new RoleRankShift(partner.Id, 101, 100)], outcome.Shifts);

        // Its holders now outrank the partner's, so an unverified holder still blocks it
        var unverified = moved with { HasUnverifiedHolder = true };
        var blocked = Context(200, pinned, unverified, partner, floor);
        Assert.Equal(RolePlacementFailure.HoldersNotVerified, Evaluate(blocked, unverified, partner, RolePlacement.Above).Failure);
        AssertPlaced(Evaluate(blocked, unverified, partner, RolePlacement.Below), 75);
    }

    [Fact]
    public void AloneOnItsLevel_EitherSpellingOfItsGap_IsTheCurrentPlace()
    {
        var (admin, user, moved) = (Fixed("Admin", 200), Fixed("User", 100), Custom("Support", 150));
        var context = Context(200, admin, user, moved);

        foreach (var outcome in new[]
                 {
                     Evaluate(context, moved, admin, RolePlacement.Below),
                     Evaluate(context, moved, user, RolePlacement.Above)
                 })
        {
            Assert.Null(outcome.Failure);
            Assert.True(outcome.IsCurrent);
            Assert.Equal(150, outcome.Rank);
            Assert.Empty(outcome.Shifts);
        }
    }

    [Fact]
    public void NoAuthority_IsRankZero_AndTheCurrentPlaceOfAnUnrankedRole()
    {
        var (admin, ranked, unranked) = (Fixed("Admin", 200), Custom("Support", 150), Custom("Auditor", 0));
        var context = Context(200, admin, ranked, unranked);

        AssertPlaced(Evaluate(context, ranked, null, RolePlacement.NoAuthority), 0);

        var current = Evaluate(context, unranked, null, RolePlacement.NoAuthority);
        Assert.True(current.IsCurrent);
        Assert.Null(current.Failure);
    }

    [Fact]
    public void Top_AboveTheCallersOwnLevel_IsAtOrAboveTheCaller()
    {
        var (admin, user, moved) = (Fixed("Admin", 200), Fixed("User", 100), Custom("Auditor", 0));
        var context = Context(200, admin, user, moved);

        Assert.Equal(RolePlacementFailure.TargetAtOrAboveCaller, Evaluate(context, moved, admin, RolePlacement.Above).Failure);
        Assert.Equal(RolePlacementFailure.TargetAtOrAboveCaller, Evaluate(context, moved, admin, RolePlacement.SameAs).Failure);
    }

    [Fact]
    public void Top_ForAnOperatorCaller_IsBoundedByTheCeiling()
    {
        var superuser = Role("Superuser", 300, isSystem: true);
        var (admin, moved) = (Fixed("Admin", 200), Custom("Auditor", 0));
        var context = Context(300, superuser, admin, moved);

        AssertPlaced(Evaluate(context, moved, admin, RolePlacement.Above), 250);
    }

    [Fact]
    public void Top_WithNoCeilingAndTheHighestRank_NeverOverflows()
    {
        var top = Custom("Top", int.MaxValue - 2);
        var moved = Custom("Auditor", 0);
        var context = Context(int.MaxValue, int.MaxValue, top, moved);

        AssertPlaced(Evaluate(context, moved, top, RolePlacement.Above), int.MaxValue - 1);
        AssertPlaced(Evaluate(context, moved, top, RolePlacement.Below), (int.MaxValue - 2) / 2);
    }

    [Fact]
    public void BelowARankZeroAnchor_HasNoRoom_AndSameAsIt_IsNoAuthority()
    {
        var (admin, floor, moved) = (Fixed("Admin", 200), Custom("Reports", 0), Custom("Support", 150));
        var context = Context(200, admin, floor, moved);

        Assert.Equal(RolePlacementFailure.NoRoom, Evaluate(context, moved, floor, RolePlacement.Below).Failure);
        AssertSameOutcome(Evaluate(context, moved, null, RolePlacement.NoAuthority),
            Evaluate(context, moved, floor, RolePlacement.SameAs));
    }

    [Fact]
    public void AboveARankZeroAnchor_IsTheGapOverRankZero()
    {
        var (user, floor, moved) = (Fixed("User", 100), Custom("Reports", 0), Custom("Support", 150));
        var context = Context(200, user, floor, moved);

        AssertSameOutcome(Evaluate(context, moved, user, RolePlacement.Below),
            Evaluate(context, moved, floor, RolePlacement.Above));
        AssertPlaced(Evaluate(context, moved, floor, RolePlacement.Above), 50);
    }

    #endregion

    #region The moved role and the anchor

    [Fact]
    public void SystemRole_IsFixed_EvenAtItsCurrentPlace()
    {
        var (admin, user) = (Fixed("Admin", 200), Role("Operator", 100, isSystem: true));
        var context = Context(300, admin, user);

        var current = Evaluate(context, user, admin, RolePlacement.Below);
        Assert.Equal(RolePlacementFailure.SystemRoleFixed, current.Failure);
        Assert.True(current.IsCurrent);
        Assert.Equal(RolePlacementFailure.SystemRoleFixed, Evaluate(context, user, null, RolePlacement.NoAuthority).Failure);
    }

    [Fact]
    public void TenantRole_IsNeverMoved_AndHasNoPlaces()
    {
        var legacy = Role("Legacy", 50, scope: RoleScope.Tenant);
        var user = Fixed("User", 100);
        var context = Context(300, legacy, user);

        Assert.Equal(RolePlacementFailure.SystemRoleFixed, Evaluate(context, legacy, user, RolePlacement.Above).Failure);
        Assert.Equal(RolePlacementFailure.SystemRoleFixed, Evaluate(context, legacy, null, RolePlacement.NoAuthority).Failure);
        Assert.Empty(RolePlacementCalculator.ListOptions(context, legacy.Id));
    }

    [Theory]
    [InlineData((int)RoleAuthorityFailure.RankAboveCaller, (int)RolePlacementFailure.RankAtOrAboveCaller)]
    [InlineData((int)RoleAuthorityFailure.RankEqualsCaller, (int)RolePlacementFailure.RankAtOrAboveCaller)]
    [InlineData((int)RoleAuthorityFailure.PermissionsNotHeld, (int)RolePlacementFailure.PermissionsNotHeld)]
    public void UnmanageableMovedRole_IsRefusedForEveryPlace(int authorityValue, int expectedValue)
    {
        var (authority, expected) = ((RoleAuthorityFailure)authorityValue, (RolePlacementFailure)expectedValue);
        var user = Fixed("User", 100);
        var moved = Role("Auditor", 0, authority: authority);
        var context = Context(200, user, moved);

        Assert.Equal(expected, Evaluate(context, moved, user, RolePlacement.Above).Failure);
        var current = Evaluate(context, moved, null, RolePlacement.NoAuthority);
        Assert.Equal(expected, current.Failure);
        Assert.True(current.IsCurrent);
    }

    [Fact]
    public void Anchor_MissingTenantOrTheMovedRole_IsNotFound()
    {
        var superuser = Role("Superuser", 300, isSystem: true);
        var legacy = Role("Admin", 200, scope: RoleScope.Tenant);
        var moved = Custom("Auditor", 0);
        var context = Context(300, superuser, legacy, Fixed("User", 100), moved);

        Assert.Equal(RolePlacementFailure.AnchorNotFound,
            RolePlacementCalculator.Evaluate(context, moved.Id, Guid.NewGuid(), RolePlacement.Above).Failure);
        Assert.Equal(RolePlacementFailure.AnchorNotFound, Evaluate(context, moved, legacy, RolePlacement.SameAs).Failure);
        Assert.Equal(RolePlacementFailure.AnchorNotFound, Evaluate(context, moved, legacy, RolePlacement.Below).Failure);
        Assert.Equal(RolePlacementFailure.AnchorNotFound, Evaluate(context, moved, moved, RolePlacement.SameAs).Failure);
        Assert.Equal(RolePlacementFailure.AnchorNotFound,
            RolePlacementCalculator.Evaluate(context, moved.Id, null, RolePlacement.Above).Failure);
    }

    [Fact]
    public void MovedRoleWithAnUnverifiedHolder_CannotBeRaised_ButCanBeLowered()
    {
        var (admin, lead, user) = (Fixed("Admin", 200), Custom("Lead", 180), Fixed("User", 100));
        var moved = Custom("Support", 150, unverified: true);
        var context = Context(200, admin, lead, user, moved);

        Assert.Equal(RolePlacementFailure.HoldersNotVerified, Evaluate(context, moved, lead, RolePlacement.Above).Failure);
        Assert.Equal(RolePlacementFailure.HoldersNotVerified, Evaluate(context, moved, lead, RolePlacement.SameAs).Failure);
        Assert.True(Evaluate(context, moved, lead, RolePlacement.Below).IsCurrent);
        AssertPlaced(Evaluate(context, moved, user, RolePlacement.Below), 50);
        AssertPlaced(Evaluate(context, moved, user, RolePlacement.SameAs), 100);
        AssertPlaced(Evaluate(context, moved, null, RolePlacement.NoAuthority), 0);

        var unranked = Custom("Auditor", 0, unverified: true);
        var fromZero = Context(200, admin, user, unranked);
        Assert.Equal(RolePlacementFailure.HoldersNotVerified, Evaluate(fromZero, unranked, user, RolePlacement.SameAs).Failure);
        Assert.Equal(RolePlacementFailure.HoldersNotVerified, Evaluate(fromZero, unranked, user, RolePlacement.Below).Failure);
    }

    [Fact]
    public void HoldersNotVerified_PrecedesNoRoom()
    {
        var (upper, lower) = (Fixed("Admin", 101), Fixed("User", 100));
        var moved = Custom("Auditor", 0, unverified: true);
        var context = Context(200, upper, lower, moved);

        Assert.Equal(RolePlacementFailure.HoldersNotVerified, Evaluate(context, moved, lower, RolePlacement.Above).Failure);
    }

    [Fact]
    public void CurrentPlace_PrecedesThePlaceRules()
    {
        // At the caller's rank minus one, alone: its gap reaches the caller, yet it is current
        var (admin, moved) = (Fixed("Admin", 200), Custom("Support", 199, unverified: true));
        var context = Context(200, admin, moved);

        var outcome = Evaluate(context, moved, admin, RolePlacement.Below);

        Assert.True(outcome.IsCurrent);
        Assert.Null(outcome.Failure);
    }

    #endregion

    #region Respacing

    [Fact]
    public void NoFreeRank_LowersTheLevelsBelowFirst()
    {
        var (admin, b, a, c) = (Fixed("Admin", 200), Custom("B", 102), Custom("A", 101), Custom("C", 50));
        var moved = Custom("Auditor", 0);
        var context = Context(200, admin, b, a, c, moved);

        var outcome = Evaluate(context, moved, b, RolePlacement.Below);

        AssertPlaced(outcome, 101);
        Assert.Equal([new RoleRankShift(a.Id, 101, 100)], outcome.Shifts);
    }

    [Fact]
    public void Lowering_ShiftsAChainJustEnough_AndKeepsTies()
    {
        var b = Custom("B", 103);
        var (a1, a2) = (Custom("A1", 102), Custom("A2", 102));
        var d = Custom("D", 101);
        var moved = Custom("Auditor", 0);
        var context = Context(200, Fixed("Admin", 200), b, a1, a2, d, Custom("E", 10), moved);

        var outcome = Evaluate(context, moved, b, RolePlacement.Below);

        AssertPlaced(outcome, 102);
        Assert.Equal(
            new[] { new RoleRankShift(a1.Id, 102, 101), new RoleRankShift(a2.Id, 102, 101), new RoleRankShift(d.Id, 101, 100) }
                .OrderBy(s => s.RoleId),
            outcome.Shifts);
        Assert.True(RolePlacementCalculator.PreservesOrder(context.Roles, moved.Id, outcome.Shifts));
    }

    [Fact]
    public void LoweringBlockedByAFixedLevel_RaisesInstead()
    {
        var (admin, b, a, user) = (Fixed("Admin", 200), Custom("B", 102), Custom("A", 101), Fixed("User", 100));
        var moved = Custom("Auditor", 0);
        var context = Context(200, admin, b, a, user, moved);

        var outcome = Evaluate(context, moved, b, RolePlacement.Below);

        AssertPlaced(outcome, 102);
        Assert.Equal([new RoleRankShift(b.Id, 102, 103)], outcome.Shifts);
    }

    [Fact]
    public void LoweringNeverReachesRankZero()
    {
        var (b, a) = (Custom("B", 2), Custom("A", 1));
        var moved = Custom("Auditor", 0);
        var context = Context(3, b, a, moved, Role("Top", 3, authority: RoleAuthorityFailure.RankEqualsCaller));

        // Lowering A to 0 would merge it into no authority; raising B hits the caller's own level
        Assert.Equal(RolePlacementFailure.NoRoom, Evaluate(context, moved, b, RolePlacement.Below).Failure);
    }

    [Fact]
    public void GapOverRankZero_WithNoRoom_RaisesTheLevelAbove()
    {
        var (a, moved) = (Custom("A", 1), Custom("Support", 50));
        var context = Context(200, Fixed("Admin", 200), a, moved);

        var outcome = Evaluate(context, moved, a, RolePlacement.Below);

        AssertPlaced(outcome, 1);
        Assert.Equal([new RoleRankShift(a.Id, 1, 2)], outcome.Shifts);
    }

    [Fact]
    public void RaisingARoleWithAnUnverifiedHolder_HasNoRoom()
    {
        var (b, a, user) = (Custom("B", 102, unverified: true), Custom("A", 101), Fixed("User", 100));
        var moved = Custom("Auditor", 0);
        var context = Context(200, Fixed("Admin", 200), b, a, user, moved);

        Assert.Equal(RolePlacementFailure.NoRoom, Evaluate(context, moved, b, RolePlacement.Below).Failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MixedLevel_WithAnyFixedRole_IsFixed(bool unmanageablePartner)
    {
        var a = Custom("A", 101);
        var partner = unmanageablePartner
            ? Role("Compliance", 101, authority: RoleAuthorityFailure.PermissionsNotHeld)
            : Fixed("User", 101);
        var (b, moved) = (Custom("B", 102), Custom("Auditor", 0));
        var context = Context(200, Fixed("Admin", 103), b, a, partner, moved, Fixed("Floor", 50));

        // Lowering hits the mixed level, raising hits Admin right above B
        Assert.Equal(RolePlacementFailure.NoRoom, Evaluate(context, moved, b, RolePlacement.Below).Failure);
    }

    [Fact]
    public void SystemRoleInsideTheCustomRange_IsAFixedLevelThatAnchors()
    {
        var (b, operatorRole, user) = (Custom("B", 102), Role("Operator", 101, isSystem: true), Fixed("User", 100));
        var moved = Custom("Auditor", 0);
        var context = Context(200, Fixed("Admin", 103), b, operatorRole, user, moved);

        Assert.Equal(RolePlacementFailure.NoRoom, Evaluate(context, moved, b, RolePlacement.Below).Failure);
        Assert.Equal(RolePlacementFailure.NoRoom, Evaluate(context, moved, operatorRole, RolePlacement.Above).Failure);
        AssertPlaced(Evaluate(context, moved, operatorRole, RolePlacement.SameAs), 101);
        Assert.Equal(RolePlacementFailure.NoRoom, Evaluate(context, moved, operatorRole, RolePlacement.Below).Failure);
        Assert.Contains(RolePlacementCalculator.ListOptions(context, moved.Id),
            option => option.Anchor == operatorRole && option.Placement == RolePlacement.SameAs);
    }

    [Fact]
    public void FirstCustomRole_UnderOnlyTheOperatorRole_TakesAPositiveRankBelowIt()
    {
        var superuser = Role("Superuser", 300, isSystem: true);
        var moved = Custom("Auditor", 0);
        var context = Context(300, superuser, moved);

        AssertPlaced(Evaluate(context, moved, superuser, RolePlacement.Below), 150);
        Assert.Equal(RolePlacementFailure.TargetOutOfRange, Evaluate(context, moved, superuser, RolePlacement.Above).Failure);
        Assert.Equal(RolePlacementFailure.TargetOutOfRange, Evaluate(context, moved, superuser, RolePlacement.SameAs).Failure);
        Assert.Equal(
            [
                ("Superuser", RolePlacement.Above, RolePlacementFailure.TargetOutOfRange, false),
                ("Superuser", RolePlacement.SameAs, RolePlacementFailure.TargetOutOfRange, false),
                ("Superuser", RolePlacement.Below, null, false),
                ((string?)null, RolePlacement.NoAuthority, null, true)
            ],
            RolePlacementCalculator.ListOptions(context, moved.Id)
                .Select(o => (o.Anchor?.Name, o.Placement, o.Outcome.Failure, o.Outcome.IsCurrent)));
    }

    [Fact]
    public void FirstCustomRole_UnderTheOperatorRole_StaysBelowANonOperatorCaller()
    {
        var superuser = Role("Superuser", 300, isSystem: true);
        var steward = Role("Steward", 200, authority: RoleAuthorityFailure.RankEqualsCaller);
        var moved = Custom("Auditor", 0);
        var context = Context(200, superuser, steward, moved);

        Assert.Equal(RolePlacementFailure.TargetAtOrAboveCaller,
            Evaluate(context, moved, superuser, RolePlacement.Below).Failure);
        Assert.Equal(RolePlacementFailure.TargetAtOrAboveCaller,
            Evaluate(context, moved, steward, RolePlacement.SameAs).Failure);
        AssertPlaced(Evaluate(context, moved, steward, RolePlacement.Below), 100);
    }

    [Fact]
    public void OperatorRoleAtTheCeiling_IsNeverShifted()
    {
        // Lower is full, so only raising Upper could open a rank, and Superuser above it never moves
        var superuser = Role("Superuser", 300, isSystem: true);
        var (upper, lower) = (Custom("Upper", 299), Fixed("Lower", 298));
        var moved = Custom("Auditor", 0);
        var context = Context(300, superuser, upper, lower, moved);

        var outcome = Evaluate(context, moved, upper, RolePlacement.Below);

        Assert.Equal(RolePlacementFailure.NoRoom, outcome.Failure);
        Assert.Equal(RolePlacementFailure.NoRoom, Evaluate(context, moved, superuser, RolePlacement.Below).Failure);
    }

    [Fact]
    public void TenantRolesInAGap_NeitherBlockNorSplitIt_AndAreNeverShifted()
    {
        // Without the legacy rows: B at 102, A at 101 and no free rank between them
        var (admin, b, a, user) = (Fixed("Admin", 200), Custom("B", 102), Custom("A", 101), Fixed("User", 100));
        var moved = Custom("Auditor", 0);
        var legacy = new[]
        {
            Role("LegacyAdmin", 101, scope: RoleScope.Tenant),
            Role("LegacyTop", 250, scope: RoleScope.Tenant),
            Role("LegacyMid", 150, scope: RoleScope.Tenant)
        };
        var platformOnly = Context(200, admin, b, a, user, moved);
        var withLegacy = Context(200, [admin, b, a, user, moved, .. legacy]);

        foreach (var (anchor, placement) in Targets(platformOnly, moved))
        {
            AssertSameOutcome(Evaluate(platformOnly, moved, anchor, placement), Evaluate(withLegacy, moved, anchor, placement));
        }

        // A tenant role at 150 would otherwise split the gap between Admin and B into two levels
        AssertPlaced(Evaluate(withLegacy, moved, b, RolePlacement.Above), 151);
        var raised = Evaluate(withLegacy, moved, b, RolePlacement.Below);
        AssertPlaced(raised, 102);
        Assert.DoesNotContain(raised.Shifts, shift => legacy.Any(role => role.Id == shift.RoleId));
        Assert.True(RolePlacementCalculator.PreservesOrder(withLegacy.Roles, moved.Id,
            [.. raised.Shifts, new RoleRankShift(legacy[0].Id, 101, 500)]));
        Assert.Equal(
            RolePlacementCalculator.ListOptions(platformOnly, moved.Id).Select(o => (o.Anchor?.Id, o.Placement)),
            RolePlacementCalculator.ListOptions(withLegacy, moved.Id).Select(o => (o.Anchor?.Id, o.Placement)));
    }

    [Fact]
    public void RaisingStopsUnderTheCallersOwnLevel()
    {
        var (b, a) = (Custom("B", 149), Custom("A", 148));
        var moved = Custom("Auditor", 0);
        var caller = Role("Steward", 150, authority: RoleAuthorityFailure.RankEqualsCaller);
        var context = Context(150, caller, b, a, Fixed("User", 147), moved);

        Assert.Equal(RolePlacementFailure.NoRoom, Evaluate(context, moved, b, RolePlacement.Below).Failure);
    }

    [Fact]
    public void RespacingCap_RefusesAMoveThatShiftsTooManyRoles()
    {
        var b = Custom("B", 102);
        var (a1, a2) = (Custom("A1", 101), Custom("A2", 101));
        var moved = Custom("Auditor", 0);
        var roles = new[] { Fixed("Admin", 200), b, a1, a2, Fixed("User", 50), moved };

        AssertPlaced(Evaluate(Context(200, roles) with { MaxRespacedRoles = 2 }, moved, b, RolePlacement.Below), 101);

        // Lowering needs two shifts, raising B needs one but Admin is fixed far above: raising wins
        var capped = Evaluate(Context(200, roles) with { MaxRespacedRoles = 1 }, moved, b, RolePlacement.Below);
        AssertPlaced(capped, 102);
        Assert.Equal([new RoleRankShift(b.Id, 102, 103)], capped.Shifts);

        var none = Evaluate(Context(200, roles) with { MaxRespacedRoles = 0 }, moved, b, RolePlacement.Below);
        Assert.Equal(RolePlacementFailure.NoRoom, none.Failure);
    }

    [Fact]
    public void PreservesOrder_DetectsAReorderAMergeAndASplit()
    {
        var (a, b, c) = (Custom("A", 10), Custom("B", 20), Custom("C", 20));
        var moved = Custom("Auditor", 0);
        var roles = new[] { a, b, c, moved };

        Assert.True(RolePlacementCalculator.PreservesOrder(roles, moved.Id, [new RoleRankShift(a.Id, 10, 5)]));
        Assert.True(RolePlacementCalculator.PreservesOrder(roles, moved.Id, [new RoleRankShift(moved.Id, 0, 50)]));
        Assert.False(RolePlacementCalculator.PreservesOrder(roles, moved.Id, [new RoleRankShift(a.Id, 10, 25)]));
        Assert.False(RolePlacementCalculator.PreservesOrder(roles, moved.Id, [new RoleRankShift(a.Id, 10, 20)]));
        Assert.False(RolePlacementCalculator.PreservesOrder(roles, moved.Id, [new RoleRankShift(b.Id, 20, 21)]));
    }

    #endregion

    #region Options

    [Fact]
    public void ListOptions_SpellsEveryLevelAndGapOnce_TopToBottom()
    {
        var superuser = Role("Superuser", 300, isSystem: true);
        var admin = Fixed("Admin", 200);
        var steward = Role("Steward", 150, authority: RoleAuthorityFailure.RankEqualsCaller);
        var (support, helpdesk) = (Custom("Support", 120), Custom("Helpdesk", 120));
        var user = Fixed("User", 100);
        var reports = Custom("Reports", 0);
        var moved = Custom("Auditor", 0);
        var context = Context(150, superuser, admin, steward, support, helpdesk, user, reports, moved);

        var options = RolePlacementCalculator.ListOptions(context, moved.Id);

        Assert.Equal(
            [
                ("Superuser", RolePlacement.Above), ("Superuser", RolePlacement.SameAs), ("Superuser", RolePlacement.Below),
                ("Admin", RolePlacement.SameAs), ("Admin", RolePlacement.Below),
                ("Steward", RolePlacement.SameAs), ("Steward", RolePlacement.Below),
                ("Helpdesk", RolePlacement.SameAs), ("Helpdesk", RolePlacement.Below),
                ("User", RolePlacement.SameAs), ("User", RolePlacement.Below),
                ((string?)null, RolePlacement.NoAuthority)
            ],
            options.Select(o => (o.Anchor?.Name, o.Placement)).ToList());

        var reasons = options.Select(o => RolePlacementCalculator.ToLockReason(o.Outcome, true)).ToList();
        Assert.Equal(
            [
                RolePlacementLockReason.AtOrAboveCallerRank, RolePlacementLockReason.AtOrAboveCallerRank,
                RolePlacementLockReason.AtOrAboveCallerRank, RolePlacementLockReason.AtOrAboveCallerRank,
                RolePlacementLockReason.AtOrAboveCallerRank, RolePlacementLockReason.AtOrAboveCallerRank,
                null, null, null, null, null, RolePlacementLockReason.CurrentPosition
            ],
            reasons);
        Assert.Equal([135, 120, 110, 100, 50], options.Where(o => Moves(o.Outcome)).Select(o => o.Outcome.Rank));
        Assert.Single(options, o => o.Outcome.IsCurrent);
    }

    [Fact]
    public void ListOptions_AloneOnItsLevel_ListsTheCurrentPlaceAsUnanchoredSameAs()
    {
        var (admin, moved, user) = (Fixed("Admin", 200), Custom("Support", 150), Fixed("User", 100));
        var context = Context(200, admin, moved, user);

        var options = RolePlacementCalculator.ListOptions(context, moved.Id);

        var current = Assert.Single(options, o => o.Outcome.IsCurrent);
        Assert.Null(current.Anchor);
        Assert.Equal(RolePlacement.SameAs, current.Placement);
        Assert.Equal(
            [
                ("Admin", RolePlacement.Above), ("Admin", RolePlacement.SameAs), (null, RolePlacement.SameAs),
                ("User", RolePlacement.SameAs), ("User", RolePlacement.Below), (null, RolePlacement.NoAuthority)
            ],
            options.Select(o => (o.Anchor?.Name, o.Placement)).ToList());
    }

    [Fact]
    public void ListOptions_InATie_AnchorsTheCurrentPlaceOnThePartner()
    {
        var (moved, partner, user) = (Custom("Support", 120), Custom("Helpdesk", 120), Fixed("User", 100));
        var context = Context(200, Fixed("Admin", 200), moved, partner, user);

        var current = Assert.Single(RolePlacementCalculator.ListOptions(context, moved.Id), o => o.Outcome.IsCurrent);

        Assert.Equal((partner.Id, RolePlacement.SameAs), (current.Anchor?.Id, current.Placement));
    }

    [Fact]
    public void ListOptions_OffersNoAuthorityEvenWithNoRoleAtRankZero()
    {
        var (user, moved) = (Fixed("User", 100), Custom("Support", 50));
        var context = Context(200, user, moved);

        var last = RolePlacementCalculator.ListOptions(context, moved.Id)[^1];

        Assert.Equal((null, RolePlacement.NoAuthority), (last.Anchor, last.Placement));
        AssertPlaced(last.Outcome, 0);
    }

    [Theory]
    [InlineData(true, null)]
    [InlineData(false, RolePlacementLockReason.RolesManageNotHeld)]
    public void ToLockReason_RolesManageNotHeldComesFirst(bool holdsRolesManage, RolePlacementLockReason? expected)
    {
        var placeable = new RolePlacementOutcome(null, false, 50, []);

        Assert.Equal(expected, RolePlacementCalculator.ToLockReason(placeable, holdsRolesManage));
        Assert.Equal(RolePlacementLockReason.RolesManageNotHeld, RolePlacementCalculator.ToLockReason(
            new RolePlacementOutcome(RolePlacementFailure.SystemRoleFixed, true, 50, []), false));
    }

    [Theory]
    [InlineData((int)RolePlacementFailure.SystemRoleFixed, RolePlacementLockReason.SystemRoleFixed)]
    [InlineData((int)RolePlacementFailure.RankAtOrAboveCaller, RolePlacementLockReason.RankAtOrAboveCaller)]
    [InlineData((int)RolePlacementFailure.PermissionsNotHeld, RolePlacementLockReason.PermissionsNotHeld)]
    [InlineData((int)RolePlacementFailure.TargetOutOfRange, RolePlacementLockReason.AtOrAboveCallerRank)]
    [InlineData((int)RolePlacementFailure.TargetAtOrAboveCaller, RolePlacementLockReason.AtOrAboveCallerRank)]
    [InlineData((int)RolePlacementFailure.HoldersNotVerified, RolePlacementLockReason.HoldersNotVerified)]
    [InlineData((int)RolePlacementFailure.NoRoom, RolePlacementLockReason.NoRoom)]
    public void ToLockReason_MapsEveryFailure(int failureValue, RolePlacementLockReason expected)
    {
        var failure = (RolePlacementFailure)failureValue;
        // A failure wins over the current place, which is reported only when nothing else applies
        Assert.Equal(expected, RolePlacementCalculator.ToLockReason(new RolePlacementOutcome(failure, true, 0, []), true));
        Assert.Equal(RolePlacementLockReason.CurrentPosition,
            RolePlacementCalculator.ToLockReason(new RolePlacementOutcome(null, true, 0, []), true));
    }

    #endregion

    #region Properties over random catalogs

    public static TheoryData<int> Seeds()
    {
        var data = new TheoryData<int>();
        for (var seed = 1; seed <= 40; seed++)
        {
            data.Add(seed);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void RandomCatalogs_EveryAllowedMoveKeepsTheRules(int seed)
    {
        var random = new Random(seed);
        for (var iteration = 0; iteration < 25; iteration++)
        {
            var context = RandomContext(random);
            foreach (var moved in context.Roles)
            {
                foreach (var (anchor, placement) in Targets(context, moved))
                {
                    var outcome = RolePlacementCalculator.Evaluate(context, moved.Id, anchor?.Id, placement);
                    if (Moves(outcome))
                    {
                        AssertKeepsTheRules(context, moved, anchor, placement, outcome);
                    }
                    else
                    {
                        Assert.Empty(outcome.Shifts);
                    }
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void RandomCatalogs_BothSpellingsOfAGapAgree(int seed)
    {
        var random = new Random(seed);
        for (var iteration = 0; iteration < 25; iteration++)
        {
            var context = RandomContext(random);
            foreach (var moved in context.Roles)
            {
                var others = context.Roles.Where(r => r.Id != moved.Id).ToList();
                var levels = others.Where(r => r.Scope == RoleScope.Platform).ToList();
                foreach (var upper in levels.Where(r => !r.IsSystem && r.Rank > 0))
                {
                    var nextLower = levels.Where(r => r.Rank < upper.Rank).Select(r => (int?)r.Rank).Max();
                    foreach (var lower in levels.Where(r => !r.IsSystem && r.Rank == nextLower))
                    {
                        AssertSameOutcome(Evaluate(context, moved, upper, RolePlacement.Below),
                            Evaluate(context, moved, lower, RolePlacement.Above));
                    }
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(Seeds))]
    public void RandomCatalogs_TheInputOrderChangesNothing_AndEveryOptionIsTheMove(int seed)
    {
        var random = new Random(seed);
        for (var iteration = 0; iteration < 25; iteration++)
        {
            var context = RandomContext(random);
            var shuffled = context with { Roles = context.Roles.OrderBy(_ => random.Next()).ToList() };

            foreach (var moved in context.Roles)
            {
                var options = RolePlacementCalculator.ListOptions(context, moved.Id);
                var shuffledOptions = RolePlacementCalculator.ListOptions(shuffled, moved.Id);
                Assert.Equal(options.Count, shuffledOptions.Count);
                foreach (var (option, other) in options.Zip(shuffledOptions))
                {
                    Assert.Equal((option.Anchor?.Id, option.Placement), (other.Anchor?.Id, other.Placement));
                    AssertSameOutcome(option.Outcome, other.Outcome);
                }

                Assert.True(options.Count(o => o.Outcome.IsCurrent) <= 1);
                foreach (var option in options.Where(o => o.Anchor is not null || o.Placement == RolePlacement.NoAuthority))
                {
                    AssertSameOutcome(option.Outcome,
                        RolePlacementCalculator.Evaluate(context, moved.Id, option.Anchor?.Id, option.Placement));
                }

                foreach (var (anchor, placement) in Targets(context, moved))
                {
                    AssertSameOutcome(RolePlacementCalculator.Evaluate(context, moved.Id, anchor?.Id, placement),
                        RolePlacementCalculator.Evaluate(shuffled, moved.Id, anchor?.Id, placement));
                }
            }
        }
    }

    [Fact]
    public void RandomCatalogs_ReachEveryKindOfOutcome()
    {
        // Guards the property tests above against catalogs too tame to respace or run out of room
        var (lowered, raised, noRoom, placed) = (0, 0, 0, 0);
        for (var seed = 1; seed <= 40; seed++)
        {
            var random = new Random(seed);
            for (var iteration = 0; iteration < 25; iteration++)
            {
                var context = RandomContext(random);
                foreach (var moved in context.Roles)
                {
                    foreach (var (anchor, placement) in Targets(context, moved))
                    {
                        var outcome = RolePlacementCalculator.Evaluate(context, moved.Id, anchor?.Id, placement);
                        placed += Moves(outcome) ? 1 : 0;
                        noRoom += outcome.Failure == RolePlacementFailure.NoRoom ? 1 : 0;
                        lowered += outcome.Shifts.Any(shift => shift.Rank < shift.PreviousRank) ? 1 : 0;
                        raised += outcome.Shifts.Any(shift => shift.Rank > shift.PreviousRank) ? 1 : 0;
                    }
                }
            }
        }

        Assert.All(new[] { lowered, raised, noRoom, placed }, count => Assert.True(count > 20, $"only {count}"));
    }

    private static void AssertKeepsTheRules(RolePlacementContext context, RolePlacementRole moved,
        RolePlacementRole? anchor, RolePlacement placement, RolePlacementOutcome outcome)
    {
        Assert.True(moved.Scope == RoleScope.Platform && !moved.IsSystem && moved.AuthorityFailure is null);
        Assert.Null(RoleRankRules.FindViolation(context.CallerRank, outcome.Rank, context.Ceiling));
        Assert.False(RoleRankRules.RaiseRequiresVerifiedHolders(moved.Rank, outcome.Rank) && moved.HasUnverifiedHolder);
        Assert.True(outcome.Shifts.Count <= context.MaxRespacedRoles);
        Assert.True(RolePlacementCalculator.PreservesOrder(context.Roles, moved.Id, outcome.Shifts));

        var byId = context.Roles.ToDictionary(r => r.Id);
        foreach (var shift in outcome.Shifts)
        {
            var role = byId[shift.RoleId];
            Assert.NotEqual(moved.Id, role.Id);
            Assert.True(role.Scope == RoleScope.Platform && !role.IsSystem && role.AuthorityFailure is null
                        && role.Rank > 0 && role.Rank < context.CallerRank);
            Assert.Equal(role.Rank, shift.PreviousRank);
            Assert.NotEqual(shift.PreviousRank, shift.Rank);
            Assert.True(shift.Rank > 0);
            Assert.Null(RoleRankRules.FindViolation(context.CallerRank, shift.Rank, context.Ceiling));
            Assert.False(shift.Rank > shift.PreviousRank && role.HasUnverifiedHolder);
        }

        // Tenant-scope roles are ignored, so they may sit anywhere
        var final = context.Roles
            .Where(r => r.Id != moved.Id && r.Scope == RoleScope.Platform)
            .ToDictionary(r => r.Id, r => outcome.Shifts.FirstOrDefault(s => s.RoleId == r.Id)?.Rank ?? r.Rank);

        switch (placement)
        {
            case RolePlacement.NoAuthority:
                Assert.Equal(0, outcome.Rank);
                break;
            case RolePlacement.SameAs:
                Assert.Equal(final[anchor!.Id], outcome.Rank);
                break;
            case RolePlacement.Above:
                Assert.True(outcome.Rank > final[anchor!.Id]);
                Assert.DoesNotContain(final.Values, rank => rank > final[anchor.Id] && rank <= outcome.Rank);
                break;
            case RolePlacement.Below:
                Assert.True(outcome.Rank < final[anchor!.Id] && outcome.Rank > 0);
                Assert.DoesNotContain(final.Values, rank => rank >= outcome.Rank && rank < final[anchor.Id]);
                break;
        }
    }

    /// <summary>Every place: each other role with each anchored placement, and no authority.</summary>
    private static IEnumerable<(RolePlacementRole? Anchor, RolePlacement Placement)> Targets(
        RolePlacementContext context, RolePlacementRole moved)
    {
        foreach (var anchor in context.Roles.Where(r => r.Id != moved.Id))
        {
            yield return (anchor, RolePlacement.Above);
            yield return (anchor, RolePlacement.SameAs);
            yield return (anchor, RolePlacement.Below);
        }

        yield return (null, RolePlacement.NoAuthority);
    }

    /// <summary>
    /// A small catalog over a narrow rank range, so ties, adjacent levels, fixed levels and
    /// respacing in both directions all occur.
    /// </summary>
    private static RolePlacementContext RandomContext(Random random)
    {
        var ceiling = random.Next(4) == 0 ? int.MaxValue : random.Next(8, 16);
        var callerRank = random.Next(0, 18);
        var count = random.Next(1, 10);
        var roles = new List<RolePlacementRole>();
        for (var i = 0; i < count; i++)
        {
            var scope = random.Next(8) == 0 ? RoleScope.Tenant : RoleScope.Platform;
            var rank = random.Next(0, 15);
            RoleAuthorityFailure? authority = rank > callerRank ? RoleAuthorityFailure.RankAboveCaller
                : rank == callerRank ? RoleAuthorityFailure.RankEqualsCaller
                : random.Next(6) == 0 ? RoleAuthorityFailure.PermissionsNotHeld
                : null;
            roles.Add(new RolePlacementRole(Guid.NewGuid(), $"R{i}", rank, scope, random.Next(8) == 0, authority,
                random.Next(4) == 0));
        }

        return new RolePlacementContext(roles, callerRank, ceiling, random.Next(1, 6));
    }

    #endregion

    #region Helpers

    private static RolePlacementRole Role(string name, int rank, bool isSystem = false,
        RoleScope scope = RoleScope.Platform, RoleAuthorityFailure? authority = null, bool unverified = false)
        => new(Guid.NewGuid(), name, rank, scope, isSystem, authority, unverified);

    private static RolePlacementRole Custom(string name, int rank, bool unverified = false)
        => Role(name, rank, unverified: unverified);

    /// <summary>
    /// A fixed level that anchors places: a custom platform role granting a permission the caller
    /// does not hold, so it is never moved or shifted.
    /// </summary>
    private static RolePlacementRole Fixed(string name, int rank)
        => Role(name, rank, authority: RoleAuthorityFailure.PermissionsNotHeld);

    /// <summary>Whether the move is allowed and changes the role's rank.</summary>
    private static bool Moves(RolePlacementOutcome outcome)
        => outcome.Failure is null && !outcome.IsCurrent;

    /// <summary>
    /// A context for a caller at <paramref name="callerRank"/> against the real ceiling; roles at or
    /// above the caller are made unmanageable, as <see cref="RoleManageAuthority.EvaluateAuthority"/> would.
    /// </summary>
    private static RolePlacementContext Context(int callerRank, params RolePlacementRole[] roles)
        => Context(callerRank, Ceiling, roles);

    private static RolePlacementContext Context(int callerRank, int ceiling, params RolePlacementRole[] roles)
        => new(roles.Select(role => role.AuthorityFailure is null && role.Rank >= callerRank
                ? role with
                {
                    AuthorityFailure = role.Rank > callerRank
                        ? RoleAuthorityFailure.RankAboveCaller
                        : RoleAuthorityFailure.RankEqualsCaller
                }
                : role).ToList(),
            callerRank, ceiling);

    private static RolePlacementOutcome Evaluate(RolePlacementContext context, RolePlacementRole moved,
        RolePlacementRole? anchor, RolePlacement placement)
        => RolePlacementCalculator.Evaluate(context, moved.Id, anchor?.Id, placement);

    private static void AssertPlaced(RolePlacementOutcome outcome, int rank)
    {
        Assert.Null(outcome.Failure);
        Assert.False(outcome.IsCurrent);
        Assert.True(Moves(outcome));
        Assert.Equal(rank, outcome.Rank);
    }

    private static void AssertSameOutcome(RolePlacementOutcome expected, RolePlacementOutcome actual)
    {
        Assert.Equal((expected.Failure, expected.IsCurrent, expected.Rank), (actual.Failure, actual.IsCurrent, actual.Rank));
        Assert.Equal(expected.Shifts, actual.Shifts);
    }

    #endregion
}
