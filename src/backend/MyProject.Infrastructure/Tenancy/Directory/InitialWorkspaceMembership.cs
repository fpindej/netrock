using Microsoft.EntityFrameworkCore;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Audit;

namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>
/// Gives a newly created ordinary account its single membership in a one-workspace installation, in the same
/// transaction that creates the account, so the account and the membership commit or roll back together.
/// <para>
/// Only the three creation paths may call this: self registration, the first external sign-in that creates the account
/// and administrative account creation. Sign-in, invitation completion, email confirmation and linking act on an
/// existing account and never enrol it, because they cannot distinguish an account that was never a member from one
/// that was removed. Nothing is enrolled when the installation record is absent (legacy deployment) or allows multiple
/// workspaces, and the count of workspaces never decides the mode.
/// </para>
/// <para>
/// The membership is an unsuspended non-owner membership with no role assignment. No role is ever chosen by name:
/// owners grant workspace roles explicitly. A platform operator is never enrolled.
/// </para>
/// </summary>
internal static class InitialWorkspaceMembership
{
    /// <summary>Workspace receipt recorded with an initial membership.</summary>
    internal const string EnrolledAction = "workspace_membership.enrolled";

    /// <summary>
    /// How many attempts of one account creation may wait for the workspace lock. Each wait is bounded by
    /// <see cref="WorkspaceWriteTransaction.LockTimeoutMilliseconds"/>, so a creation that keeps meeting a held lock
    /// fails in about that many waits instead of exhausting the execution strategy.
    /// </summary>
    internal const int LockAttempts = 2;

    /// <param name="db">A context whose account-creation transaction is open and has no directory scope.</param>
    extension(MyProjectDbContext db)
    {
        /// <summary>
        /// Call first in every attempt of the account-creation transaction, before any Identity write, so the scope
        /// precedes every savepoint. Reads the persisted deployment mode and, only in one-workspace mode, binds the
        /// transaction to the configured workspace.
        /// </summary>
        /// <param name="ct">Cancels the read.</param>
        /// <returns>The workspace to enrol into, or <c>null</c> when the deployment mode gives no implicit membership.</returns>
        internal async Task<Guid?> BindInitialWorkspaceAsync(CancellationToken ct)
        {
            if (!db.Database.IsRelational())
            {
                return null;
            }

            if (db.Database.CurrentTransaction is null)
            {
                throw new InvalidOperationException("An initial membership requires the account-creation transaction.");
            }

            // At most one row by its check constraint. Read-only at runtime, changed only during offline maintenance.
            var installation = await db.Set<WorkspaceInstallation>().AsNoTracking()
                .Select(i => new { i.DefaultWorkspaceId, i.Multiple })
                .SingleOrDefaultAsync(ct);
            if (installation is not { Multiple: false })
            {
                return null;
            }

            await DirectoryTransaction.BindWorkspaceAsync(db, installation.DefaultWorkspaceId, ct);
            return installation.DefaultWorkspaceId;
        }

        /// <summary>
        /// Inserts the initial membership and its workspace receipt inside the transaction that
        /// <see cref="BindInitialWorkspaceAsync"/> bound, after the account and its global roles were saved and before
        /// the commit. Throws, which rolls back the account, when the membership cannot be stored exactly.
        /// </summary>
        /// <param name="tenantId">The workspace returned by <see cref="BindInitialWorkspaceAsync"/>.</param>
        /// <param name="userId">The account created in this transaction.</param>
        /// <param name="membershipId">Fixed by the caller across retries.</param>
        /// <param name="receiptId">Fixed by the caller across retries.</param>
        /// <param name="occurredAt">The creation time, in UTC.</param>
        /// <param name="ct">Cancels the statements.</param>
        /// <returns><c>true</c> when enrolled, <c>false</c> when the account holds a platform operator role.</returns>
        internal async Task<bool> EnrolInitialMemberAsync(Guid tenantId, Guid userId, Guid membershipId,
            Guid receiptId, DateTime occurredAt, CancellationToken ct)
        {
            if (userId == Guid.Empty || membershipId == Guid.Empty || receiptId == Guid.Empty)
            {
                throw new ArgumentException("An initial membership needs nonempty identifiers.");
            }

            if (!await DirectoryTransaction.MatchesWorkspaceAsync(db, tenantId, ct))
            {
                throw new InvalidOperationException("An initial membership requires a transaction bound to the workspace.");
            }

            // Operators never receive workspace access from their platform appointment.
            if (await db.UserRoles.AnyAsync(ur => ur.UserId == userId
                    && db.Roles.Where(RoleAuthorityRules.IsPlatformOperatorRoleExpression).Any(r => r.Id == ur.RoleId), ct))
            {
                return false;
            }

            // A new account cannot have another membership yet. Allow concurrent signups while serializing
            // against suspension, deletion and governance changes. The transaction already holds the account.
            await db.Database.ExecuteSqlRawAsync(WorkspaceWriteTransaction.LockTimeoutSql, ct);
            var locked = await db.Database.SqlQuery<int>($"""
                SELECT 1 AS "Value" FROM auth."Workspaces" WHERE "Id" = {tenantId} FOR SHARE
                """).ToListAsync(ct);
            if (locked is not [1])
            {
                throw new InvalidOperationException("The configured workspace does not exist.");
            }

            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO auth."WorkspaceMemberships"
                    ("TenantId", "Id", "UserId", "Owner", "OwnerApprovedAfterLockId", "Suspended")
                VALUES ({tenantId}, {membershipId}, {userId}, false, NULL, false)
                """, ct);

            // A policy or trigger may suppress a write. Commit only exactly the intended membership.
            var stored = await db.Set<WorkspaceMembership>()
                .Where(m => m.TenantId == tenantId && m.UserId == userId)
                .Select(m => new
                {
                    m.Id,
                    m.IsOwner,
                    m.IsSuspended,
                    m.OwnerApprovedAfterLockId,
                    Assigned = db.Set<WorkspaceRoleAssignment>()
                        .Any(a => a.TenantId == m.TenantId && a.MembershipId == m.Id)
                })
                .AsNoTracking()
                .ToListAsync(ct);
            if (stored is not [{ IsOwner: false, IsSuspended: false, OwnerApprovedAfterLockId: null, Assigned: false } membership]
                || membership.Id != membershipId)
            {
                throw new InvalidOperationException("The initial membership was not stored.");
            }

            await db.AppendWorkspaceAuditAsync(tenantId, receiptId, membershipId, EnrolledAction, occurredAt, ct,
                membershipId);
            return true;
        }
    }
}

/// <summary>
/// Keeps the same membership and receipt IDs and a bounded lock budget across all retries of one account creation.
/// Construct this once outside the execution strategy.
/// </summary>
internal sealed class InitialWorkspaceEnrolment
{
    private readonly Guid _membershipId = Guid.NewGuid();
    private readonly Guid _receiptId = Guid.NewGuid();
    private int _timeouts;

    /// <summary>
    /// Returns true for an enrolled account or an intentionally excluded platform operator. On the final lock
    /// timeout return false so the caller rolls back account creation and uses its normal provisioning failure.
    /// Earlier timeouts reach the execution strategy, which retries in a fresh transaction.
    /// </summary>
    internal async Task<bool> TryCompleteAsync(MyProjectDbContext db, Guid tenantId, Guid userId,
        DateTime occurredAt, CancellationToken ct)
    {
        try
        {
            await db.EnrolInitialMemberAsync(tenantId, userId, _membershipId, _receiptId, occurredAt, ct);
            return true;
        }
        catch (Exception exception) when (PlatformOperatorGuard.IsLockTimeout(exception))
        {
            if (++_timeouts < InitialWorkspaceMembership.LockAttempts)
            {
                throw;
            }

            return false;
        }
    }
}
