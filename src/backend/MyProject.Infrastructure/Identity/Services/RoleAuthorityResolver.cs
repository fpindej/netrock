using System.Collections.Frozen;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// Database-backed <see cref="IRoleAuthorityResolver"/>. Loads the user's role assignments,
/// their role metadata and their permission claims in a single query, joining
/// <c>UserRoles</c> to <c>Roles</c> and role claims by role id.
/// <para>
/// Permissions: a held platform-operator role (<see cref="RoleAuthorityRules.IsPlatformOperatorRole"/>)
/// yields exactly the wildcard. Otherwise each role contributes only its effective claims
/// (<see cref="RolePermissionPolicy.Effective"/>), so platform-scope claims on a tenant-scope role and
/// unknown stored values are ignored, and a grants-all flag on a tenant-scope role grants nothing.
/// </para>
/// <para>
/// Single-tenant behaviour: <see cref="TenantScopeKind.SingleTenant"/> and
/// <see cref="TenantScopeKind.System"/> both resolve every role the user holds. Every other kind
/// fails closed to <see cref="UserAuthority.Empty"/>: <see cref="TenantScopeKind.Unresolved"/>
/// by design, and <see cref="TenantScopeKind.Tenant"/> until tenant filtering is added here, so
/// a tenant scope can never silently resolve platform-wide roles.
/// </para>
/// <para>
/// Multitenancy seam: once roles live on tenant memberships, the membership roles are
/// filtered by the scope's tenant here, the only place that resolves authority from them, and the
/// rank and permission set are split per scope (platform and tenant). Consumers keep calling this
/// resolver unchanged.
/// </para>
/// <para>
/// Uses the scoped <see cref="MyProjectDbContext"/>, so a call made inside an open transaction
/// participates in it.
/// </para>
/// </summary>
internal sealed class RoleAuthorityResolver(MyProjectDbContext dbContext) : IRoleAuthorityResolver
{
    /// <inheritdoc />
    public async Task<UserAuthority> ResolveAsync(Guid userId, TenantScope scope,
        CancellationToken cancellationToken = default)
    {
        // Allow-list of understood kinds: anything else (Unresolved, Tenant, or a future
        // kind) resolves no authority. The tenant membership filter is added here later.
        if (scope.Kind is not (TenantScopeKind.SingleTenant or TenantScopeKind.System))
        {
            return UserAuthority.Empty;
        }

        var roles = await dbContext.UserRoles
            .AsNoTracking()
            .Where(ur => ur.UserId == userId)
            .Join(dbContext.Roles,
                ur => ur.RoleId,
                r => r.Id,
                (_, r) => new
                {
                    r.Id,
                    r.Name,
                    r.Rank,
                    r.Scope,
                    r.GrantsAllPermissions,
                    Permissions = dbContext.RoleClaims
                        .Where(rc => rc.RoleId == r.Id
                                     && rc.ClaimType == AppPermissions.ClaimType
                                     && rc.ClaimValue != null)
                        .Select(rc => rc.ClaimValue)
                        .ToList()
                })
            .ToListAsync(cancellationToken);

        if (roles.Count == 0)
        {
            return UserAuthority.Empty;
        }

        var permissions = roles.Any(r => RoleAuthorityRules.IsPlatformOperatorRole(r.Scope, r.GrantsAllPermissions))
            ? UserAuthority.WildcardOnly
            : roles.SelectMany(r => RolePermissionPolicy.Effective(r.Scope, r.Permissions))
                .ToFrozenSet(StringComparer.Ordinal);

        return new UserAuthority(
            RoleIds: roles.Select(r => r.Id).ToList(),
            RoleNames: roles.Select(r => r.Name).OfType<string>().ToList(),
            HierarchyRank: roles.Max(r => r.Rank),
            Permissions: permissions);
    }
}
