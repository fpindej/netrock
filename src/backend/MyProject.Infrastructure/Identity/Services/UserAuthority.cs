using System.Collections.Frozen;
using MyProject.Application.Identity.Constants;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// The effective authority a user holds in one tenant scope, produced by
/// <see cref="IRoleAuthorityResolver"/>. Every authority decision derived from roles (token
/// claims, the current-user permission list, hierarchy checks, the escalation guard, the user
/// assignment rule and role management authority, which reads the rank, the held permissions and the held role ids)
/// reads from this record rather than querying roles directly.
/// <para>
/// Multitenancy seam: today this is a single combined view over platform-scope and tenant-scope
/// roles. A later change splits it per scope (platform and tenant ranks and permission sets) with
/// <see cref="HierarchyRank"/> and <see cref="Permissions"/> remaining the combined values consumers
/// read; until then the shape stays as is.
/// </para>
/// </summary>
/// <param name="RoleIds">The ids of the roles the user holds in the scope.</param>
/// <param name="RoleNames">The display names of the roles the user holds in the scope.</param>
/// <param name="HierarchyRank">
/// The highest rank among the held roles, or <c>0</c> when the user holds none. In a future
/// multi-tenant mode, acting on tenant users by virtue of a platform rank requires the same
/// audited elevation as the wildcard permission; it must not be granted implicitly here.
/// </param>
/// <param name="Permissions">
/// Either exactly <c>{ <see cref="AppPermissions.Wildcard"/> }</c> when any held role is a
/// platform-operator role (<see cref="RoleAuthorityRules.IsPlatformOperatorRole"/>), or the ordinal
/// union of the held roles' effective permissions (<see cref="RolePermissionPolicy.Effective"/>).
/// </param>
internal sealed record UserAuthority(
    IReadOnlyList<Guid> RoleIds,
    IReadOnlyList<string> RoleNames,
    int HierarchyRank,
    IReadOnlySet<string> Permissions)
{
    /// <summary>
    /// The immutable permission set held by a user with any platform-operator role.
    /// </summary>
    public static IReadOnlySet<string> WildcardOnly { get; } =
        new[] { AppPermissions.Wildcard }.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// The authority of a user with no roles, and of any scope the resolver does not resolve:
    /// no roles, rank <c>0</c> and no permissions. Its collections are immutable.
    /// </summary>
    public static UserAuthority Empty { get; } =
        new([], [], 0, FrozenSet<string>.Empty);
}
