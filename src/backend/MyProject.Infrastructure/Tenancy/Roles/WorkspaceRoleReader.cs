using Microsoft.EntityFrameworkCore;
using MyProject.Application.Tenancy.Roles;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Infrastructure.Tenancy.Roles;

/// <summary>
/// The only reader of stored workspace role grants for role administration. Stored values pass through
/// <see cref="RolePermissionPolicy.EffectiveForWorkspace"/>, so an inert code is never listed or compared.
/// </summary>
internal static class WorkspaceRoleReader
{
    /// <summary>
    /// Reads roles of <paramref name="tenantId"/> in the caller's transaction, which must already be bound to that
    /// workspace and revalidated. Untracked, so nothing the context tracks can mask committed state.
    /// </summary>
    /// <param name="db">A unit of work whose transaction is bound to <paramref name="tenantId"/>.</param>
    /// <param name="tenantId">The routed workspace.</param>
    /// <param name="roleId">One role, or null for every role of the workspace.</param>
    /// <param name="ct">Cancels the read.</param>
    /// <returns>Roles ordered by rank descending, then ordinal name and identifier.</returns>
    internal static async Task<List<WorkspaceRoleView>> LoadAsync(MyProjectDbContext db, Guid tenantId, Guid? roleId,
        CancellationToken ct)
    {
        var rows = await db.Set<WorkspaceRole>()
            .AsNoTracking()
            .Where(r => r.TenantId == tenantId && (roleId == null || r.Id == roleId))
            .Select(r => new
            {
                r.Id,
                r.Name,
                r.Rank,
                Permissions = db.Set<WorkspaceRolePermission>()
                    .Where(p => p.TenantId == tenantId && p.RoleId == r.Id)
                    .Select(p => p.Permission)
                    .ToList(),
                Holders = db.Set<WorkspaceRoleAssignment>().Count(a => a.TenantId == tenantId && a.RoleId == r.Id)
            })
            .ToListAsync(ct);

        return rows
            .Select(r => new WorkspaceRoleView(r.Id, r.Name, r.Rank,
                RolePermissionPolicy.EffectiveForWorkspace(r.Permissions).Order(StringComparer.Ordinal).ToArray(),
                r.Holders))
            .OrderByDescending(r => r.Rank)
            .ThenBy(r => r.Name, StringComparer.Ordinal)
            .ThenBy(r => r.Id)
            .ToList();
    }
}
