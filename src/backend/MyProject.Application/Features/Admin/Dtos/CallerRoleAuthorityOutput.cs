namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// The caller's own authority over roles in the platform scope.
/// </summary>
/// <param name="Rank">
/// The highest rank among the caller’s platform roles, or 0 without platform roles.
/// </param>
/// <param name="HighestRoles">
/// The roles the caller holds at <paramref name="Rank"/>, sorted by name (ordinal). Several when
/// roles tie, none when the caller holds no roles.
/// </param>
/// <param name="CanManageRoles">Whether the caller holds the <c>platform.roles.manage</c> permission.</param>
/// <param name="NewRoleRankRange">
/// The ranks the caller may give a new custom role, or <c>null</c> when only rank <c>0</c> is
/// possible because the caller's rank, or the custom role rank ceiling, is <c>0</c>. Creating a role
/// still requires
/// <paramref name="CanManageRoles"/>.
/// </param>
/// <param name="TenantRankCeiling">
/// The exclusive upper bound of any custom role's rank (the lowest built-in platform role rank), or
/// <c>null</c> when no built-in platform role is defined.
/// </param>
public record CallerRoleAuthorityOutput(
    int Rank,
    IReadOnlyList<RoleReferenceOutput> HighestRoles,
    bool CanManageRoles,
    RankRangeOutput? NewRoleRankRange,
    int? TenantRankCeiling
);
