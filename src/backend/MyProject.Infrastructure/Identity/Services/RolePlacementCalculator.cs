using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Identity.Constants;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// One stored role as <see cref="RolePlacementCalculator"/> sees it.
/// </summary>
/// <param name="Id">The role's id.</param>
/// <param name="Name">The role's name, which orders the roles of one level (ordinal).</param>
/// <param name="Rank">The role's stored rank.</param>
/// <param name="Scope">
/// The role's scope. Only a role in the ladder's scope takes part. Any other role is ignored,
/// so it is never a level, an anchor, moved or spaced out.
/// </param>
/// <param name="IsSystem">Whether the role is a built-in role, whose rank is fixed.</param>
/// <param name="AuthorityFailure">
/// Why the caller cannot manage the role (<see cref="RoleManageAuthority.EvaluateAuthority"/>), or
/// <c>null</c> when they can.
/// </param>
/// <param name="HasUnverifiedHolder">Whether a user holding the role has no verified email.</param>
internal sealed record RolePlacementRole(
    Guid Id,
    string Name,
    int Rank,
    RoleScope Scope,
    bool IsSystem,
    RoleAuthorityFailure? AuthorityFailure,
    bool HasUnverifiedHolder);

/// <summary>
/// Everything <see cref="RolePlacementCalculator"/> decides on.
/// </summary>
/// <param name="Roles">The roles from one catalog, the moved role included; a role of any other scope is ignored.</param>
/// <param name="CallerRank">The caller's platform hierarchy rank.</param>
/// <param name="Ceiling">
/// The exclusive upper bound of a custom role's rank (<see cref="RoleRankRules.TenantRankCeiling"/>, the
/// lowest built-in platform rank).
/// </param>
/// <param name="MaxRespacedRoles">The most roles one move may shift to make room; a move that needs more has no room.</param>
/// <param name="Scope">Platform by default. A workspace supplies only its own local roles and an independent ceiling.</param>
internal sealed record RolePlacementContext(
    IReadOnlyList<RolePlacementRole> Roles,
    int CallerRank,
    int Ceiling,
    int MaxRespacedRoles = RolePlacementCalculator.DefaultMaxRespacedRoles,
    RoleScope Scope = RoleScope.Platform);

/// <summary>
/// Why a move is refused, in the order <see cref="RolePlacementCalculator.Evaluate(RolePlacementContext, Guid, Guid?, RolePlacement)"/> checks it.
/// </summary>
internal enum RolePlacementFailure
{
    /// <summary>The moved role is a system role or not a platform-scope role.</summary>
    SystemRoleFixed,

    /// <summary>The moved role's rank is at or above the caller's rank.</summary>
    RankAtOrAboveCaller,

    /// <summary>The moved role grants a permission the caller does not hold.</summary>
    PermissionsNotHeld,

    /// <summary>The anchor is missing, is the moved role or is not a platform-scope role.</summary>
    AnchorNotFound,

    /// <summary>The place is above every rank a custom role may hold.</summary>
    TargetOutOfRange,

    /// <summary>The place is at or above the caller's rank.</summary>
    TargetAtOrAboveCaller,

    /// <summary>
    /// The move places the role above its current level (out of a tie included, even when its rank
    /// number stays the same) while a holder's email is unverified.
    /// </summary>
    HoldersNotVerified,

    /// <summary>No rank is free at the place and the roles around it cannot be spaced out.</summary>
    NoRoom
}

/// <summary>
/// A role another role's move shifts to make room.
/// </summary>
/// <param name="RoleId">The shifted role.</param>
/// <param name="PreviousRank">Its rank before the move.</param>
/// <param name="Rank">Its rank after the move.</param>
internal sealed record RoleRankShift(Guid RoleId, int PreviousRank, int Rank);

/// <summary>
/// What a move does.
/// </summary>
/// <param name="Failure">Why the move is refused, or <c>null</c> when it is allowed (or changes nothing).</param>
/// <param name="IsCurrent">Whether the place is where the role already is, so the move changes nothing.</param>
/// <param name="Rank">
/// The moved role's rank after the move: its current rank unless the move is allowed. An allowed move
/// can keep the rank when it only shifts other roles, such as a tied partner lowered to split a tie.
/// </param>
/// <param name="Shifts">The other roles shifted to make room, ordered by role id; empty unless the move is allowed.</param>
internal sealed record RolePlacementOutcome(
    RolePlacementFailure? Failure,
    bool IsCurrent,
    int Rank,
    IReadOnlyList<RoleRankShift> Shifts);

/// <summary>
/// One place of the placement read model, with what a move there does.
/// </summary>
/// <param name="Anchor">The anchor role, or <c>null</c> for no authority and for the current place of a role alone on its level.</param>
/// <param name="Placement">Where the place is relative to the anchor.</param>
/// <param name="Outcome">What moving the role there does.</param>
internal sealed record RolePlacementCandidate(
    RolePlacementRole? Anchor,
    RolePlacement Placement,
    RolePlacementOutcome Outcome);

/// <summary>
/// The single definition of placing a role relative to other roles, shared by the placement read
/// model (<c>GET /api/v1/admin/roles/{id}/placements</c>, through <see cref="ListOptions"/>) and the
/// move (<c>PUT /api/v1/admin/roles/{id}/position</c>, through <see cref="Evaluate(RolePlacementContext, Guid, Guid?, RolePlacement)"/>), so a place
/// the read model offers is exactly a move the endpoint accepts. Pure: it never queries or logs.
/// <para>
/// Scope: the platform catalog excludes legacy roles. A workspace supplies a separate local catalog. Any other scope is
/// dropped on entry: it is never a level, an anchor, a role to move or a role to shift, so it can
/// neither block nor split a gap.
/// </para>
/// <para>
/// Levels: the roles sharing one rank form a level, ordered by rank, highest first. The levels are
/// those of every platform role except the moved role, plus rank <c>0</c>, which always exists. <see cref="RolePlacement.SameAs"/> gives the anchor's rank, <see cref="RolePlacement.Above"/>
/// and <see cref="RolePlacement.Below"/> a new level in the gap between the anchor's level and the
/// next level up or down (the midpoint, never at or under rank <c>0</c>, and under
/// <see cref="RoleRankRules.MaxSettableRank(int, int)"/> plus one), and
/// <see cref="RolePlacement.NoAuthority"/> rank <c>0</c>. <c>Below(L)</c> and <c>Above(next lower
/// level)</c> spell the same gap and give the same rank. <c>SameAs</c> a rank-0 anchor is rank
/// <c>0</c>, like <c>NoAuthority</c>; <c>Below</c> a rank-0 anchor has no room.
/// </para>
/// <para>
/// Respacing: when a gap holds no free integer, the levels below it shift down just enough to open
/// one, and only if that fails the levels above it shift up. A level shifts only as a whole and only
/// when every role on it is movable: a platform custom role above rank <c>0</c> that the caller manages
/// (so below the caller's rank). System roles, rank <c>0</c>, roles the caller cannot manage and the
/// bound under the caller are fixed. Shifting up raises roles, so every role shifted
/// up must have only verified holders. A shift never merges or reorders levels: for every pair of
/// roles other than the moved one, which one outranks the other is unchanged
/// (<see cref="PreservesOrder"/>). A move that would shift more than
/// <see cref="RolePlacementContext.MaxRespacedRoles"/> roles has no room.
/// </para>
/// <para>
/// The moved role must pass the rules of a rank change (<c>UpdateRoleAsync</c>): a platform custom
/// role, managed by the caller (<see cref="RoleManageAuthority.EvaluateAuthority"/>), a new rank
/// allowed by <see cref="RoleRankRules.FindViolation(int, int, int)"/>, and verified holders when
/// raised (<see cref="RoleRankRules.RaiseRequiresVerifiedHolders"/>). A move to where the role
/// already is changes nothing.
/// </para>
/// </summary>
internal static class RolePlacementCalculator
{
    /// <summary>The default most roles one move may shift.</summary>
    public const int DefaultMaxRespacedRoles = 100;

    /// <summary>
    /// Evaluates moving a role to a place.
    /// </summary>
    /// <param name="context">The roles, the caller's rank and the ceiling.</param>
    /// <param name="movedRoleId">The role to move; must be one of <see cref="RolePlacementContext.Roles"/>.</param>
    /// <param name="anchorRoleId">The anchor role; ignored for <see cref="RolePlacement.NoAuthority"/>.</param>
    /// <param name="placement">Where to place the role relative to the anchor.</param>
    /// <returns>What the move does, or the first reason it is refused.</returns>
    public static RolePlacementOutcome Evaluate(RolePlacementContext context, Guid movedRoleId,
        Guid? anchorRoleId, RolePlacement placement)
    {
        var moved = context.Roles.Single(role => role.Id == movedRoleId);
        var others = Others(context, movedRoleId);
        var anchor = anchorRoleId is { } id
            ? others.FirstOrDefault(role => role.Id == id)
            : null;

        var target = ResolveTarget(others, anchor, placement, context.Ceiling,
            allowFirstLevel: context.Scope == RoleScope.Tenant && anchorRoleId is null);
        return Evaluate(context, moved, others, target);
    }

    /// <summary>
    /// Lists the places the role could be moved to, highest first: <c>Above</c> the top level, then
    /// for each level <c>SameAs</c> it and <c>Below</c> it, then <c>NoAuthority</c>. A gap is spelled
    /// <c>Below</c> the level over it, or <c>Above</c> the level under it when no custom role sits on
    /// the level over it; the anchor of a level is its first platform role by name (ordinal). Rank
    /// <c>0</c> is offered only as <c>NoAuthority</c>. The role's current place is listed once: as
    /// <c>SameAs</c> another role of its level, as <c>SameAs</c> with no anchor when it is alone on its
    /// level, or as <c>NoAuthority</c> at rank <c>0</c>. A role that is not platform-scope has no places.
    /// </summary>
    /// <param name="context">The roles, the caller's rank and the ceiling.</param>
    /// <param name="movedRoleId">The role to move; must be one of <see cref="RolePlacementContext.Roles"/>.</param>
    /// <returns>The places with what moving the role there does.</returns>
    public static IReadOnlyList<RolePlacementCandidate> ListOptions(RolePlacementContext context, Guid movedRoleId)
    {
        var moved = context.Roles.Single(role => role.Id == movedRoleId);
        if (moved.Scope != context.Scope)
        {
            return [];
        }

        var others = Others(context, movedRoleId);
        var levelRanks = others.Select(role => role.Rank).Append(0).Distinct().OrderDescending().ToList();
        var anchors = others
            .GroupBy(role => role.Rank)
            .ToDictionary(group => group.Key, group => group
                .OrderBy(role => role.Name, StringComparer.Ordinal)
                .ThenBy(role => role.Id)
                .First());

        List<(RolePlacementRole? Anchor, RolePlacement Placement)> places = [];
        for (var i = 0; i < levelRanks.Count; i++)
        {
            var rank = levelRanks[i];
            var upperAnchor = i > 0 ? anchors.GetValueOrDefault(levelRanks[i - 1]) : null;
            var anchor = anchors.GetValueOrDefault(rank);

            // The gap over this level
            if (upperAnchor is not null)
            {
                places.Add((upperAnchor, RolePlacement.Below));
            }
            else if (anchor is not null)
            {
                places.Add((anchor, RolePlacement.Above));
            }

            if (rank > 0 && anchor is not null)
            {
                places.Add((anchor, RolePlacement.SameAs));
            }
        }

        if (context.Scope == RoleScope.Tenant && others.Count == 0)
        {
            places.Add((null, RolePlacement.Above));
        }
        places.Add((null, RolePlacement.NoAuthority));

        List<RolePlacementCandidate> candidates = [];
        var currentListed = false;
        foreach (var (anchor, placement) in places)
        {
            var target = ResolveTarget(others, anchor, placement, context.Ceiling,
                allowFirstLevel: context.Scope == RoleScope.Tenant && anchor is null);
            var outcome = Evaluate(context, moved, others, target);
            if (!outcome.IsCurrent)
            {
                candidates.Add(new RolePlacementCandidate(anchor, placement, outcome));
                continue;
            }

            if (currentListed)
            {
                continue;
            }

            currentListed = true;

            // A gap holding the role means it is alone on its level: listed as that level, unanchored
            candidates.Add(placement is RolePlacement.Above or RolePlacement.Below
                ? new RolePlacementCandidate(null, RolePlacement.SameAs, outcome)
                : new RolePlacementCandidate(anchor, placement, outcome));
        }

        return candidates;
    }

    /// <summary>
    /// The read model's reason for a place: <see cref="RolePlacementLockReason.RolesManageNotHeld"/>
    /// first, then the outcome's failure, then <see cref="RolePlacementLockReason.CurrentPosition"/>.
    /// </summary>
    /// <param name="outcome">What moving the role there does.</param>
    /// <param name="holdsRolesManage">Whether the caller holds <c>platform.roles.manage</c>, which the move endpoint requires.</param>
    /// <returns>The first reason the caller cannot move the role there, or <c>null</c> when they can.</returns>
    public static RolePlacementLockReason? ToLockReason(RolePlacementOutcome outcome, bool holdsRolesManage)
    {
        if (!holdsRolesManage)
        {
            return RolePlacementLockReason.RolesManageNotHeld;
        }

        return outcome.Failure switch
        {
            null => outcome.IsCurrent ? RolePlacementLockReason.CurrentPosition : null,
            RolePlacementFailure.SystemRoleFixed => RolePlacementLockReason.SystemRoleFixed,
            RolePlacementFailure.RankAtOrAboveCaller => RolePlacementLockReason.RankAtOrAboveCaller,
            RolePlacementFailure.PermissionsNotHeld => RolePlacementLockReason.PermissionsNotHeld,
            RolePlacementFailure.TargetOutOfRange or RolePlacementFailure.TargetAtOrAboveCaller
                => RolePlacementLockReason.AtOrAboveCallerRank,
            RolePlacementFailure.HoldersNotVerified => RolePlacementLockReason.HoldersNotVerified,
            // No room, an anchor that is not found (ListOptions only anchors to listed platform roles,
            // so it never offers one) and any failure added later never read as placeable
            _ => RolePlacementLockReason.NoRoom
        };
    }

    /// <summary>
    /// Whether a move keeps the order of every other platform role: for every pair of platform roles
    /// other than the moved one, the sign of their rank difference is unchanged. A role of any other
    /// scope is ignored, as by the placement itself.
    /// </summary>
    /// <param name="roles">Every role with its rank before the move.</param>
    /// <param name="movedRoleId">The moved role, which is left out.</param>
    /// <param name="shifts">The shifted roles.</param>
    /// <param name="scope">The ladder being checked.</param>
    /// <returns><c>true</c> when no pair of other roles changes order, merges or splits.</returns>
    public static bool PreservesOrder(IEnumerable<RolePlacementRole> roles, Guid movedRoleId,
        IReadOnlyCollection<RoleRankShift> shifts, RoleScope scope = RoleScope.Platform)
    {
        var shifted = shifts.ToDictionary(shift => shift.RoleId, shift => shift.Rank);
        var ordered = roles
            .Where(role => role.Id != movedRoleId && role.Scope == scope)
            .Select(role => (Before: role.Rank, After: shifted.GetValueOrDefault(role.Id, role.Rank)))
            .OrderBy(pair => pair.Before)
            .ToList();

        // Sorted by the old rank, consecutive pairs decide the whole order
        for (var i = 1; i < ordered.Count; i++)
        {
            var before = ordered[i].Before.CompareTo(ordered[i - 1].Before);
            var after = ordered[i].After.CompareTo(ordered[i - 1].After);
            if (before != after)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Where a place puts the role: an exact rank, or an open gap between two ranks.
    /// </summary>
    /// <param name="Exact">The exact rank, or <c>null</c> for a gap.</param>
    /// <param name="Low">The gap's exclusive lower bound: the level under it.</param>
    /// <param name="High">The gap's exclusive upper bound: the level over it, or the ceiling.</param>
    private sealed record Target(int? Exact, int Low, int High)
    {
        /// <summary>Whether the role at this rank is already at the place.</summary>
        public bool Contains(int rank) => Exact is { } exact ? exact == rank : Low < rank && rank < High;
    }

    /// <summary>
    /// Resolves a place against the levels of the other roles.
    /// </summary>
    /// <returns>
    /// The target; <c>null</c> when the anchor is missing; a gap with no integer under rank 0 for
    /// <c>Below</c> a rank-0 anchor.
    /// </returns>
    private static Target? ResolveTarget(List<RolePlacementRole> others, RolePlacementRole? anchor,
        RolePlacement placement, int ceiling, bool allowFirstLevel)
    {
        // A lone workspace role can leave the base without a peer for an anchor.
        if (allowFirstLevel && others.Count == 0 && placement == RolePlacement.Above)
        {
            return new Target(null, 0, ceiling);
        }

        if (placement == RolePlacement.NoAuthority)
        {
            return new Target(0, 0, 0);
        }

        if (anchor is null)
        {
            return null;
        }

        switch (placement)
        {
            case RolePlacement.SameAs:
                return new Target(anchor.Rank, 0, 0);

            case RolePlacement.Above:
            {
                var next = others.Where(role => role.Rank > anchor.Rank).Select(role => (int?)role.Rank).Min();
                return new Target(null, anchor.Rank, next ?? ceiling);
            }

            case RolePlacement.Below:
            {
                if (anchor.Rank <= 0)
                {
                    // Nothing exists under rank 0
                    return new Target(null, -1, 0);
                }

                var next = others.Where(role => role.Rank < anchor.Rank).Select(role => (int?)role.Rank).Max();
                return new Target(null, Math.Max(next ?? 0, 0), anchor.Rank);
            }

            default:
                return null;
        }
    }

    private static RolePlacementOutcome Evaluate(RolePlacementContext context, RolePlacementRole moved,
        List<RolePlacementRole> others, Target? target)
    {
        var isCurrent = target?.Contains(moved.Rank) ?? false;

        RolePlacementOutcome Refuse(RolePlacementFailure failure) => new(failure, isCurrent, moved.Rank, []);

        if (moved.Scope != context.Scope || moved.IsSystem)
        {
            return Refuse(RolePlacementFailure.SystemRoleFixed);
        }

        switch (moved.AuthorityFailure)
        {
            case RoleAuthorityFailure.PermissionsNotHeld:
                return Refuse(RolePlacementFailure.PermissionsNotHeld);
            case not null:
                return Refuse(RolePlacementFailure.RankAtOrAboveCaller);
        }

        if (target is null)
        {
            return Refuse(RolePlacementFailure.AnchorNotFound);
        }

        if (isCurrent)
        {
            return new RolePlacementOutcome(null, true, moved.Rank, []);
        }

        if (target.Exact is { } exact)
        {
            return RoleRankRules.FindViolation(context.CallerRank, exact, context.Ceiling) is { } violation
                ? Refuse(ToFailure(violation))
                : RoleRankRules.RaiseRequiresVerifiedHolders(moved.Rank, exact) && moved.HasUnverifiedHolder
                    ? Refuse(RolePlacementFailure.HoldersNotVerified)
                    : new RolePlacementOutcome(null, false, exact, []);
        }

        // Every rank the caller may set is under this bound
        var bound = RoleRankRules.MaxSettableRank(context.CallerRank, context.Ceiling) is { } settable
            ? settable.Max + 1
            : 0;
        if (target.Low >= bound)
        {
            var lowest = target.Low == int.MaxValue ? int.MaxValue : target.Low + 1;
            return Refuse(RoleRankRules.FindViolation(context.CallerRank, lowest, context.Ceiling) is { } violation
                ? ToFailure(violation)
                : RolePlacementFailure.TargetAtOrAboveCaller);
        }

        // The whole gap is over the role (the gap holding it is the current place), so the move raises it
        if (target.Low >= moved.Rank && moved.HasUnverifiedHolder)
        {
            return Refuse(RolePlacementFailure.HoldersNotVerified);
        }

        var high = Math.Min(target.High, bound);
        if (high - target.Low >= 2)
        {
            return new RolePlacementOutcome(null, false, Midpoint(target.Low, high), []);
        }

        var room = TryLower(context, others, target.Low, high) ?? TryRaise(context, others, target.Low, target.High, bound);
        if (room is null)
        {
            return Refuse(RolePlacementFailure.NoRoom);
        }

        return new RolePlacementOutcome(null, false, Midpoint(room.Value.Low, room.Value.High),
            room.Value.Shifts.OrderBy(shift => shift.RoleId).ToList());
    }

    /// <summary>
    /// Opens a free integer under <paramref name="high"/> by shifting the levels from
    /// <paramref name="low"/> down, each just enough to stay under the one above it.
    /// </summary>
    /// <returns>The new gap and the shifts, or <c>null</c> when a fixed level, rank 0 or the cap is in the way.</returns>
    private static (int Low, int High, List<RoleRankShift> Shifts)? TryLower(RolePlacementContext context,
        List<RolePlacementRole> others, int low, int high)
    {
        var levels = others
            .Where(role => role.Rank <= low)
            .GroupBy(role => role.Rank)
            .OrderByDescending(level => level.Key)
            .ToList();

        List<RoleRankShift> shifts = [];
        var above = high - 1;
        var newLow = low;
        var first = true;
        foreach (var level in levels)
        {
            var newRank = Math.Min(level.Key, above - 1);
            if (newRank == level.Key)
            {
                break;
            }

            if (newRank <= 0 || !IsMovable(context, level))
            {
                return null;
            }

            shifts.AddRange(level.Select(role => new RoleRankShift(role.Id, role.Rank, newRank)));
            if (shifts.Count > context.MaxRespacedRoles)
            {
                return null;
            }

            if (first)
            {
                newLow = newRank;
            }

            first = false;
            above = newRank;
        }

        // An empty gap over rank 0 with no role at 0: rank 0 itself never moves
        if (first && low <= 0)
        {
            return null;
        }

        return (newLow, high, shifts);
    }

    /// <summary>
    /// Opens a free integer over <paramref name="low"/> by shifting the levels from
    /// <paramref name="high"/> up, each just enough to stay over the one below it.
    /// </summary>
    /// <returns>
    /// The new gap and the shifts, or <c>null</c> when the gap is bounded by the caller's rank or the
    /// ceiling, or a fixed level, a role with an unverified holder, the bound or the cap is in the way.
    /// </returns>
    private static (int Low, int High, List<RoleRankShift> Shifts)? TryRaise(RolePlacementContext context,
        List<RolePlacementRole> others, int low, int high, int bound)
    {
        // Rank 0, the caller's own rank and the ceiling never move
        if (high <= 0 || high >= bound)
        {
            return null;
        }

        var levels = others
            .Where(role => role.Rank >= high)
            .GroupBy(role => role.Rank)
            .OrderBy(level => level.Key)
            .ToList();

        List<RoleRankShift> shifts = [];
        var below = low + 1;
        var newHigh = high;
        var first = true;
        foreach (var level in levels)
        {
            var newRank = Math.Max(level.Key, below + 1);
            if (newRank == level.Key)
            {
                break;
            }

            if (newRank >= bound || !IsMovable(context, level) || level.Any(role => role.HasUnverifiedHolder))
            {
                return null;
            }

            shifts.AddRange(level.Select(role => new RoleRankShift(role.Id, role.Rank, newRank)));
            if (shifts.Count > context.MaxRespacedRoles)
            {
                return null;
            }

            if (first)
            {
                newHigh = newRank;
            }

            first = false;
            below = newRank;
        }

        return (low, newHigh, shifts);
    }

    /// <summary>
    /// The in-scope roles other than the moved one: the only roles a placement decides on.
    /// </summary>
    private static List<RolePlacementRole> Others(RolePlacementContext context, Guid movedRoleId)
        => context.Roles
            .Where(role => role.Id != movedRoleId && role.Scope == context.Scope)
            .ToList();

    /// <summary>
    /// Whether every role on a level may be shifted: a custom role above rank 0 that the
    /// caller manages, below the caller's rank.
    /// </summary>
    private static bool IsMovable(RolePlacementContext context, IEnumerable<RolePlacementRole> level)
        => level.All(role => role.Scope == context.Scope
                             && !role.IsSystem
                             && role.Rank > 0
                             && role.Rank < context.CallerRank
                             && role.AuthorityFailure is null);

    /// <summary>The midpoint of an open interval holding at least one integer, without overflow.</summary>
    private static int Midpoint(int low, int high) => low + (high - low) / 2;

    private static RolePlacementFailure ToFailure(RoleRankViolation violation) => violation switch
    {
        RoleRankViolation.OutOfRange => RolePlacementFailure.TargetOutOfRange,
        _ => RolePlacementFailure.TargetAtOrAboveCaller
    };
}
