using System.Collections.Frozen;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>
/// One active membership's grants at the time of the read. Ownership is a governance
/// decision and never synthesizes a wildcard. This value cannot authorize global actions.
/// </summary>
/// <param name="TenantId">The workspace whose membership was checked.</param>
/// <param name="UserId">The authenticated account.</param>
/// <param name="MembershipId">The current membership, distinct from any earlier membership.</param>
/// <param name="IsOwner">Whether the member owns the workspace.</param>
/// <param name="Rank">Highest assigned workspace rank, or zero without roles.</param>
/// <param name="RoleIds">Only roles assigned to this membership in this workspace.</param>
/// <param name="Permissions">Recognized workspace permissions from those roles.</param>
internal sealed record WorkspaceAuthority(
    Guid TenantId,
    Guid UserId,
    Guid MembershipId,
    bool IsOwner,
    int Rank,
    IReadOnlySet<Guid> RoleIds,
    IReadOnlySet<string> Permissions);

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

            // These legacy permissions control global account operations, even though
            // the single-installation catalogue groups them under tenant roles.
            var grants = RolePermissionPolicy.Effective(RoleScope.Tenant, member.Roles.SelectMany(r => r.Permissions))
                .Where(p => p is not (AppPermissions.Users.Manage or AppPermissions.Users.ManageTwoFactor))
                .ToFrozenSet(StringComparer.Ordinal);

            return new WorkspaceAuthority(tenantId, userId, member.Id, member.IsOwner,
                member.Roles.Select(r => r.Rank).DefaultIfEmpty().Max(),
                member.Roles.Select(r => r.Id).ToFrozenSet(), grants);
        }
    }
}
