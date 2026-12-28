using System.Data;
using System.Collections.Frozen;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Authentication.Models;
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
        /// Reads an active membership and its roles in one snapshot. Approved owners receive the local
        /// catalog. Other members receive only their effective assignments. A missing, suspended or revoked membership, a locked account or an
        /// inactive or frozen workspace yields null.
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
                return await db.ReadBoundWorkspaceAuthorityAsync(userId, tenantId, cancellationToken);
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

        /// <summary>
        /// Run a directory read in a fresh read-only snapshot on each attempt. Revalidate the session and
        /// workspace together before the operation decides whether this membership may see the requested data.
        /// </summary>
        internal async Task<T> ReadWorkspaceSnapshotAsync<T>(Guid tenantId, ValidatedSession session,
            TimeProvider timeProvider, Func<WorkspaceAuthority?, CancellationToken, Task<T>> read, CancellationToken ct)
        {
            if (!db.Database.IsRelational() || db.Database.CurrentTransaction is not null)
            {
                throw new InvalidOperationException("A workspace snapshot needs its own relational transaction.");
            }

            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
            {
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
                await db.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", token);
                await DirectoryTransaction.BindWorkspaceAsync(db, tenantId, token);
                var authority = await db.IsSessionCurrentAsync(session, timeProvider, token)
                    ? await LoadAsync(db, session.UserId, tenantId, token)
                    : null;
                var result = await read(authority, token);
                await transaction.CommitAsync(token);
                return result;
            }, ct);
        }

        /// <summary>
        /// Reads the same authority inside a write transaction that the caller has already bound to
        /// <paramref name="tenantId"/>, after acquiring its locks. Any other transaction state yields null.
        /// </summary>
        /// <param name="userId">Account established by authentication.</param>
        /// <param name="tenantId">The workspace the caller's transaction is bound to.</param>
        /// <param name="cancellationToken">Cancellation for the database read.</param>
        /// <returns>Current workspace authority, or null when access is denied.</returns>
        internal async Task<WorkspaceAuthority?> ReadBoundWorkspaceAuthorityAsync(Guid userId, Guid tenantId,
            CancellationToken cancellationToken)
        {
            return userId != Guid.Empty && await DirectoryTransaction.MatchesWorkspaceAsync(db, tenantId, cancellationToken)
                ? await LoadAsync(db, userId, tenantId, cancellationToken)
                : null;
        }
    }

    /// <summary>
    /// Owners who can keep this workspace open. A failed-sign-in throttle is temporary and
    /// never changes ownership. Administrative revocation persists beyond account unlock.
    /// </summary>
    internal static IQueryable<WorkspaceMembership> RecoverableOwners(MyProjectDbContext db) =>
        from m in db.Set<WorkspaceMembership>()
        join u in db.Users on m.UserId equals u.Id
        where m.IsOwner && !m.IsSuspended
            && u.EmailConfirmed && u.InvitedAt == null
            && !db.Set<AdministrativeLock>().Any(l => l.UserId == u.Id)
            && m.OwnerApprovedAfterLockId == db.Set<OwnershipRevocation>()
                .Where(r => r.UserId == u.Id).Select(r => (Guid?)r.LockId).FirstOrDefault()
        select m;

    private static async Task<WorkspaceAuthority?> LoadAsync(MyProjectDbContext db, Guid userId,
        Guid tenantId, CancellationToken cancellationToken)
    {
        // Evaluate owner availability and the caller's own approval in the same snapshot as grants.
        // Another eligible owner keeps the workspace available, never the compromised membership.
        var owners = RecoverableOwners(db).Where(m => m.TenantId == tenantId);
        var member = await db.Set<WorkspaceMembership>()
            .AsSingleQuery()
            .Where(m => m.TenantId == tenantId && m.UserId == userId && !m.IsSuspended)
            .Where(m => db.Set<WorkspaceInstallation>().Any(i => i.Multiple || i.DefaultWorkspaceId == tenantId))
            .Where(m => !db.Set<AdministrativeLock>().Any(l => l.UserId == m.UserId))
            .Where(m => owners.Any(owner => !m.IsOwner || owner.Id == m.Id))
            .Join(db.Set<Workspace>().Where(w => w.Status == WorkspaceStatus.Active),
                m => m.TenantId, w => w.Id, (m, workspace) => new
                {
                    workspace.Name,
                    Multiple = db.Set<WorkspaceInstallation>().Any(i => i.Multiple),
                    m.Id,
                    m.IsOwner,
                    LatestLock = db.Set<OwnershipRevocation>().Where(r => r.UserId == m.UserId).Select(r => (Guid?)r.LockId).FirstOrDefault(),
                    Verified = db.Users.Any(u => u.Id == m.UserId && u.EmailConfirmed && u.InvitedAt == null),
                    Roles = (from assignment in db.Set<WorkspaceRoleAssignment>()
                             join role in db.Set<WorkspaceRole>()
                                 on new { assignment.TenantId, assignment.RoleId } equals new { role.TenantId, RoleId = role.Id }
                             where assignment.TenantId == m.TenantId && assignment.MembershipId == m.Id
                             select new
                             {
                                 role.Id,
                                 role.Rank,
                                 assignment.DelegationApprovedAfterLockId,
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

        // RecoverableOwners verified this exact owner in the same snapshot. Keep the
        // assigned roles and rank intact so demotion immediately restores independent grants.
        var grants = member.IsOwner
            ? RolePermissionPolicy.WorkspaceGrants
            : RolePermissionPolicy.EffectiveForWorkspace(member.Roles.SelectMany(r => r.Permissions));

        // An administrative lock invalidates all older delegations even after unlock. Neither
        // a higher personal role nor a previously approved role can extend a fresh delegation.
        var delegations = member.Roles.Where(r => member.Verified && r.Rank > 0
            && r.DelegationApprovedAfterLockId == member.LatestLock
            && r.Permissions.Contains(AppPermissions.WorkspaceMembers.Manage, StringComparer.Ordinal)).ToArray();
        if (!member.IsOwner && delegations.Length == 0 && grants.Contains(AppPermissions.WorkspaceMembers.Manage))
        {
            grants = grants.Where(p => p != AppPermissions.WorkspaceMembers.Manage).ToFrozenSet(StringComparer.Ordinal);
        }
        return new WorkspaceAuthority(tenantId, member.Name, userId, member.Id, member.IsOwner,
            member.Roles.Select(r => r.Rank).DefaultIfEmpty().Max(),
            member.Roles.Select(r => r.Id).ToFrozenSet(), grants)
        {
            Multiple = member.Multiple,
            DelegationRank = delegations.Select(r => r.Rank).DefaultIfEmpty().Max(),
            DelegatingRoleIds = delegations.Select(r => r.Id).ToFrozenSet()
        };
    }
}
