using System.Collections.Frozen;
using MyProject.Application.Identity.Constants;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// The platform authority a user holds, produced by <see cref="IRoleAuthorityResolver.ResolvePlatformAsync"/>.
/// Every authority decision derived from roles (request principal claims, the current-user permission list,
/// hierarchy checks, the escalation guard, the user assignment rule and role management authority, which reads
/// the rank, the held permissions and the held role ids) reads from this record rather than querying roles directly.
/// <para>
/// It never carries the wildcard or a tenant-scope permission. Workspace decisions must use the separate
/// workspace authority, which has no platform rank.
/// </para>
/// </summary>
/// <param name="RoleIds">The ids of the platform-scope roles the user holds.</param>
/// <param name="RoleNames">The display names of the platform-scope roles the user holds.</param>
/// <param name="HierarchyRank">
/// The highest rank among the held platform-scope roles, or <c>0</c> when the user holds none. Acting on tenant
/// users by virtue of a platform rank requires audited elevation; it must not be granted implicitly here.
/// </param>
/// <param name="Permissions">
/// Every platform-scope permission (<see cref="AppPermissions.Platform"/>) when any held role is a
/// platform-operator role (<see cref="RoleAuthorityRules.IsPlatformOperatorRole"/>), otherwise the ordinal
/// union of the held roles' effective platform-scope permissions (<see cref="RolePermissionPolicy.Effective"/>).
/// </param>
internal sealed record UserAuthority(
    IReadOnlyList<Guid> RoleIds,
    IReadOnlyList<string> RoleNames,
    int HierarchyRank,
    IReadOnlySet<string> Permissions)
{
    /// <summary>
    /// The authority of a user with no platform role, and of any request that restores none:
    /// no roles, rank <c>0</c> and no permissions. Its collections are immutable.
    /// </summary>
    public static UserAuthority Empty { get; } =
        new([], [], 0, FrozenSet<string>.Empty);
}
