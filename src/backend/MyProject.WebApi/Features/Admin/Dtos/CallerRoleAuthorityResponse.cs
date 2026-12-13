using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Admin.Dtos;

/// <summary>
/// The caller's own authority over roles.
/// </summary>
public class CallerRoleAuthorityResponse
{
    /// <summary>
    /// The caller's hierarchy rank: the highest rank among the roles they hold, or 0 without roles.
    /// Today this combines platform and tenant roles; a later multi-tenant version reports them
    /// separately.
    /// </summary>
    public int Rank { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The roles the caller holds at their rank, sorted by name. Several when roles tie, empty when
    /// the caller holds no roles.
    /// </summary>
    public IReadOnlyList<RoleReferenceResponse> HighestRoles { [UsedImplicitly] get; [UsedImplicitly] init; } = [];

    /// <summary>
    /// Whether the caller holds the roles.manage permission, which every role mutation requires.
    /// </summary>
    public bool CanManageRoles { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The ranks the caller may give a new custom role, or null when only rank 0 is possible because
    /// the caller's rank, or the tenant rank ceiling, is 0. Creating a role still requires canManageRoles.
    /// </summary>
    public RankRangeResponse? NewRoleRankRange { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The exclusive upper bound of any custom role's rank (the lowest platform role rank), or null
    /// when no platform role is defined.
    /// </summary>
    public int? TenantRankCeiling { [UsedImplicitly] get; [UsedImplicitly] init; }
}
