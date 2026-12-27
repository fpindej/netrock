using System.Collections.Frozen;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// Database-backed <see cref="IRoleAuthorityResolver"/>. Loads the user's platform-scope role assignments,
/// their role metadata and their permission claims in a single query, joining <c>UserRoles</c> to
/// <c>Roles</c> and role claims by role id.
/// <para>
/// Permissions: a held platform-operator role (<see cref="RoleAuthorityRules.IsPlatformOperatorRole"/>)
/// yields every platform-scope permission by name, never the wildcard. Otherwise each role contributes only
/// its effective claims (<see cref="RolePermissionPolicy.Effective"/>) that are platform-scope permissions,
/// so unknown stored values and tenant-scope permissions are ignored. Tenant-scope roles are never loaded.
/// </para>
/// <para>
/// Uses the scoped <see cref="MyProjectDbContext"/>, so a call made inside an open transaction
/// participates in it.
/// </para>
/// </summary>
internal sealed class RoleAuthorityResolver(MyProjectDbContext dbContext) : IRoleAuthorityResolver
{
    /// <inheritdoc />
    public async Task<UserAuthority> ResolvePlatformAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var roles = await LoadRolesAsync(userId, cancellationToken);
        if (roles.Count == 0)
        {
            return UserAuthority.Empty;
        }

        // Expand the operator role by name, so no wildcard reaches a platform request and a tenant-scope
        // permission held through a platform role never authorizes there.
        var permissions = roles.Any(r => RoleAuthorityRules.IsPlatformOperatorRole(r.Scope, r.GrantsAllPermissions))
            ? PlatformPermissions
            : roles.SelectMany(r => r.Permissions)
                .Where(PlatformPermissions.Contains)
                .ToFrozenSet(StringComparer.Ordinal);

        return new UserAuthority(
            RoleIds: roles.Select(r => r.Id).ToList(),
            RoleNames: roles.Select(r => r.Name).OfType<string>().ToList(),
            HierarchyRank: roles.Max(r => r.Rank),
            Permissions: permissions);
    }

    private static readonly FrozenSet<string> PlatformPermissions =
        AppPermissions.Platform.ToFrozenSet(StringComparer.Ordinal);

    /// <summary>
    /// Loads the held platform-scope roles in one query, matched by role id, with only their effective stored permissions
    /// (<see cref="RolePermissionPolicy.Effective"/>).
    /// </summary>
    private async Task<List<HeldRole>> LoadRolesAsync(Guid userId, CancellationToken cancellationToken)
    {
        var rows = await dbContext.UserRoles
            .AsNoTracking()
            .Where(ur => ur.UserId == userId)
            .Join(dbContext.Roles,
                ur => ur.RoleId,
                r => r.Id,
                (_, r) => r)
            .Where(r => r.Scope == RoleScope.Platform)
            .Select(r => new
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

        return rows.Select(r => new HeldRole(r.Id, r.Name, r.Rank, r.Scope, r.GrantsAllPermissions,
            RolePermissionPolicy.Effective(r.Scope, r.Permissions))).ToList();
    }

    private sealed record HeldRole(Guid Id, string? Name, int Rank, RoleScope Scope, bool GrantsAllPermissions,
        IReadOnlyList<string> Permissions);
}
