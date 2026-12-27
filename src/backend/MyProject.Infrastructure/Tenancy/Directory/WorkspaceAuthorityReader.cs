using System.Collections.Frozen;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>Reads workspace grants independently of the global Identity store.</summary>
internal static class WorkspaceAuthorityReader
{
    /// <param name="db">The current unit of work, including any transaction and locks.</param>
    extension(MyProjectDbContext db)
    {
        /// <summary>
        /// Reads an active membership and its roles in one snapshot. A roleless member has
        /// empty grants. Missing or suspended membership and inactive workspaces yield null.
        /// Call again inside each protected write attempt after acquiring the required locks.
        /// </summary>
        /// <param name="userId">Account established by authentication.</param>
        /// <param name="scope">The explicit target workspace.</param>
        /// <param name="cancellationToken">Cancellation for the database read.</param>
        /// <returns>Current workspace authority, or null when access is denied.</returns>
        public async Task<WorkspaceAuthority?> ReadWorkspaceAuthorityAsync(Guid userId, TenantScope scope,
            CancellationToken cancellationToken = default)
        {
            if (userId == Guid.Empty || scope.Kind != TenantScopeKind.Tenant || scope.TenantId is not { } tenantId)
            {
                return null;
            }

            if (!db.Database.IsRelational())
            {
                return await LoadAsync(db, userId, tenantId, cancellationToken);
            }

            // A write or other caller-owned transaction must already be bound to this workspace.
            // Account visibility alone can expose an owner flag without any of the workspace grants.
            if (db.Database.CurrentTransaction is not null)
            {
                return await DirectoryTransaction.MatchesWorkspaceAsync(db, tenantId, cancellationToken)
                    ? await LoadAsync(db, userId, tenantId, cancellationToken)
                    : null;
            }

            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                await DirectoryTransaction.BindWorkspaceAsync(db, tenantId, ct);
                var authority = await LoadAsync(db, userId, tenantId, ct);
                await transaction.CommitAsync(ct);
                return authority;
            }, cancellationToken);
        }
    }

    private static async Task<WorkspaceAuthority?> LoadAsync(MyProjectDbContext db, Guid userId,
        Guid tenantId, CancellationToken cancellationToken)
    {
        var member = await db.Set<WorkspaceMembership>()
            .AsSingleQuery()
            .Where(m => m.TenantId == tenantId && m.UserId == userId && !m.IsSuspended)
            .Where(m => db.Set<Workspace>().Any(w => w.Id == m.TenantId && w.Status == WorkspaceStatus.Active))
            .Select(m => new
            {
                m.Id,
                m.IsOwner,
                Roles = (from assignment in db.Set<WorkspaceRoleAssignment>()
                         join role in db.Set<WorkspaceRole>()
                             on new { assignment.TenantId, assignment.RoleId } equals new { role.TenantId, RoleId = role.Id }
                         where assignment.TenantId == m.TenantId && assignment.MembershipId == m.Id
                         select new
                         {
                             role.Id,
                             role.Rank,
                             Permissions = db.Set<WorkspaceRolePermission>()
                                 .Where(p => p.TenantId == role.TenantId && p.RoleId == role.Id)
                                 .Select(p => p.Permission)
                                 .ToList()
                         }).ToList()
            })
            .SingleOrDefaultAsync(cancellationToken);

        if (member is null)
        {
            return null;
        }

        var grants = RolePermissionPolicy.EffectiveForWorkspace(member.Roles.SelectMany(r => r.Permissions));

        return new WorkspaceAuthority(tenantId, userId, member.Id, member.IsOwner,
            member.Roles.Select(r => r.Rank).DefaultIfEmpty().Max(),
            member.Roles.Select(r => r.Id).ToFrozenSet(), grants);
    }
}
