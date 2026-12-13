using Microsoft.EntityFrameworkCore;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Infrastructure.Features.Admin.Services;

/// <summary>
/// One role of the catalog with what the read models need to report it.
/// </summary>
/// <param name="Role">The role, read without tracking.</param>
/// <param name="UserCount">The number of users assigned to the role.</param>
/// <param name="Permissions">
/// The permissions the role's stored claims effectively grant (<see cref="RolePermissionPolicy.Effective"/>),
/// the list the API reports for the role.
/// </param>
/// <param name="AuthorityPermissions">
/// The permissions a caller must hold to manage or assign the role
/// (<see cref="RolePermissionPolicy.EffectiveForAuthority"/>): the wildcard for a platform-operator role.
/// </param>
internal sealed record RoleCatalogEntry(
    ApplicationRole Role,
    int UserCount,
    IReadOnlyList<string> Permissions,
    IReadOnlyList<string> AuthorityPermissions);

/// <summary>
/// The single loader of the role catalog: for the read models, the role list
/// (<c>AdminService.GetRolesAsync</c>), the user role-assignment read model
/// (<c>AdminService.GetUserRoleAssignmentAsync</c>) and the role placements
/// (<c>RoleManagementService.GetRolePlacementsAsync</c>), and for the one mutation that decides on
/// the whole catalog, the role move (<c>RoleManagementService.SetRolePositionAsync</c>, inside its
/// transaction). Three queries (roles, user counts, permission
/// claims), whatever the number of roles; stored claims pass through <see cref="RolePermissionPolicy"/>
/// here, so no consumer reads raw role claims.
/// <para>
/// Multitenancy seam: today every role is returned. Once roles are per tenant, this is the one place
/// where the catalog is filtered to the active tenant's roles and the platform roles, so the read
/// models and the role move built on it need no change.
/// </para>
/// </summary>
internal static class RoleCatalogReader
{
    /// <summary>
    /// Loads every role with its user count and effective permissions, ordered by rank, highest first,
    /// then by name (ordinal).
    /// </summary>
    /// <param name="dbContext">The database context to read from.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The role catalog.</returns>
    public static async Task<IReadOnlyList<RoleCatalogEntry>> LoadAsync(MyProjectDbContext dbContext,
        CancellationToken cancellationToken)
    {
        var roles = await dbContext.Roles
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        var roleCounts = await dbContext.UserRoles
            .GroupBy(ur => ur.RoleId)
            .Select(g => new { RoleId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.RoleId, x => x.Count, cancellationToken);

        var roleClaims = (await dbContext.RoleClaims
                .Where(rc => rc.ClaimType == AppPermissions.ClaimType)
                .Select(rc => new { rc.RoleId, rc.ClaimValue })
                .ToListAsync(cancellationToken))
            .ToLookup(rc => rc.RoleId, rc => rc.ClaimValue);

        return roles
            .OrderByDescending(role => role.Rank)
            .ThenBy(role => role.Name, StringComparer.Ordinal)
            .Select(role =>
            {
                var permissions = RolePermissionPolicy.Effective(role.Scope, roleClaims[role.Id]);

                return new RoleCatalogEntry(
                    role,
                    roleCounts.GetValueOrDefault(role.Id),
                    permissions,
                    RolePermissionPolicy.EffectiveForAuthority(role.Scope, role.GrantsAllPermissions, permissions));
            })
            .ToList();
    }
}
