using System.Data;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Audit;

namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>
/// Redeems a platform owner nomination for its recipient in one workspace-scoped transaction, the sibling of
/// <see cref="WorkspaceWriteTransaction"/> for an account that holds no authority in the workspace yet. Each attempt
/// of the retrying execution strategy begins a fresh READ COMMITTED transaction, binds the workspace, bounds every
/// lock wait and takes, in this order: the nominee and owner accounts in ID order (<c>FOR NO KEY UPDATE</c>, which holds off locks,
/// deletion, stamp and email changes), the nominee's session (<c>FOR SHARE</c>, which holds off revocation), the
/// workspace (<c>FOR NO KEY UPDATE</c>, which holds off status changes and other workspace writes), the exact offer
/// (<c>FOR UPDATE</c>, which holds off cancellation and replacement) and every owner membership plus the nominee's own,
/// in <c>Id</c> order (<c>FOR UPDATE</c>).
/// <para>
/// The lock statements decide nothing. After the last wait, separate statements read the session, account, offer,
/// workspace and owners, each from a snapshot that includes everything committed while the attempt waited. Every
/// rejection is <see cref="WorkspaceWriteOutcome.Missing"/>, so a caller cannot tell a wrong recipient, a stale
/// receipt, an expired offer or a recoverable owner apart from an offer that does not exist.
/// </para>
/// <para>
/// The offer is the operator's decision, represented by its immutable audit ID, so the nominator is not re-checked.
/// Acceptance demotes and suspends every other owner (none of whom is recoverable), promotes the nominee's existing
/// unsuspended membership or inserts a new one, activates a pending workspace, deletes the offer and appends a receipt
/// whose ID is the offer ID and whose actor is the promoted membership, all in the same transaction. A workspace
/// suspension is never lifted, and a suspended nominee membership is never reinstated.
/// </para>
/// </summary>
internal static class WorkspaceOwnerAcceptance
{
    /// <summary>The receipt action of an accepted nomination.</summary>
    internal const string AcceptedAction = "workspace.owner_accepted";

    /// <param name="db">A unit of work without an open transaction.</param>
    extension(MyProjectDbContext db)
    {
        /// <summary>
        /// Locks, revalidates the session, account, offer and workspace, applies the ownership change and commits, on
        /// every attempt.
        /// </summary>
        /// <param name="tenantId">The routed workspace, never a value from a request body.</param>
        /// <param name="offerId">The nomination being accepted, also its audit ID.</param>
        /// <param name="session">The current request's validated session, which must be the nominee's.</param>
        /// <param name="timeProvider">Clock for session and offer expiry, read after every wait.</param>
        /// <param name="cancellationToken">Cancels waits before the commit. The commit itself is not cancellable.</param>
        /// <returns>
        /// <see cref="WorkspaceWriteOutcome.Success"/>, <see cref="WorkspaceWriteOutcome.Missing"/> for any invalid or
        /// stale request, or <see cref="WorkspaceWriteOutcome.Busy"/> when a lock wait timed out before any commit.
        /// </returns>
        /// <exception cref="WorkspaceWriteOutcomeUnknownException">The commit failed and may have succeeded.</exception>
        public async Task<WorkspaceWriteOutcome> AcceptOwnerOfferAsync(Guid tenantId, Guid offerId,
            ValidatedSession session, TimeProvider timeProvider, CancellationToken cancellationToken)
        {
            if (!db.Database.IsRelational() || db.Database.CurrentTransaction is not null)
            {
                throw new InvalidOperationException("Owner acceptance needs a relational database and its own transaction.");
            }

            if (tenantId == Guid.Empty || offerId == Guid.Empty || session.UserId == Guid.Empty
                || session.SessionId == Guid.Empty)
            {
                return WorkspaceWriteOutcome.Missing;
            }

            // Fixed across attempts, used only when the nominee has no membership yet.
            var newMembershipId = Guid.NewGuid();
            var nomineeId = session.UserId;

            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
            {
                try
                {
                    return await AttemptAsync(ct);
                }
                catch (Exception exception) when (PlatformOperatorGuard.IsLockTimeout(exception))
                {
                    // The attempt rolled back before any commit, so the caller may repeat the request.
                    return WorkspaceWriteOutcome.Busy;
                }
            }, cancellationToken);

            async Task<WorkspaceWriteOutcome> AttemptAsync(CancellationToken ct)
            {
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
                await DirectoryTransaction.BindAcceptanceAsync(db, tenantId, offerId, ct);
                await db.Database.ExecuteSqlRawAsync(WorkspaceWriteTransaction.LockTimeoutSql, ct);

                // Owner eligibility also depends on the account (e.g. email confirmation).
                // Discover the lock set first. Reject a newly added owner after the workspace
                // lock instead of taking account locks out of order.
                var accounts = await db.Set<WorkspaceMembership>()
                    .Where(m => m.TenantId == tenantId && m.IsOwner)
                    .Select(m => m.UserId).ToListAsync(ct);
                accounts.Add(nomineeId);
                var accountIds = accounts.Distinct().ToArray();
                await db.Database.ExecuteSqlAsync(
                    $"""SELECT 1 FROM auth."Users" WHERE "Id" = ANY({accountIds}) ORDER BY "Id" FOR NO KEY UPDATE""", ct);
                await db.Database.ExecuteSqlAsync(
                    $"""SELECT 1 FROM auth."Sessions" WHERE "Id" = {session.SessionId} FOR SHARE""", ct);
                await db.Database.ExecuteSqlAsync(
                    $"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = {tenantId} FOR NO KEY UPDATE""", ct);
                await db.Database.ExecuteSqlAsync($"""
                    SELECT 1 FROM auth."WorkspaceOwnerOffers" WHERE "TenantId" = {tenantId} AND "Id" = {offerId}
                    FOR UPDATE
                    """, ct);
                await db.Database.ExecuteSqlAsync($"""
                    SELECT 1 FROM auth."WorkspaceMemberships"
                    WHERE "TenantId" = {tenantId} AND ("Owner" OR "UserId" = {nomineeId})
                    ORDER BY "Id" FOR UPDATE
                    """, ct);

                // Recovery is the one decision that relies on the absence of another eligible
                // owner. Fail closed if policy drift since startup could hide that membership.
                // The lock statement above holds the table against concurrent policy DDL.
                if (await db.Database.SqlQueryRaw<bool>("""
                    SELECT EXISTS (
                        SELECT FROM pg_catalog.pg_policy
                        WHERE polrelid = 'auth."WorkspaceMemberships"'::regclass AND NOT polpermissive
                    ) AS "Value"
                    """).SingleAsync(ct))
                {
                    throw new InvalidOperationException("Verify workspace membership policies before changing ownership.");
                }

                if (!await db.IsSessionCurrentAsync(session, timeProvider, ct)
                    || !await db.Set<WorkspaceInstallation>().AnyAsync(i => i.Multiple || i.DefaultWorkspaceId == tenantId, ct)
                    || await db.Set<WorkspaceMembership>().AnyAsync(m => m.TenantId == tenantId && m.IsOwner
                        && !accountIds.Contains(m.UserId), ct)
                    || await PlatformOperatorGuard.OperatorAssignments(db).AnyAsync(r => r.UserId == nomineeId, ct))
                {
                    return WorkspaceWriteOutcome.Missing;
                }

                var nominee = await db.Users
                    .Where(u => u.Id == nomineeId)
                    .Select(u => new
                    {
                        u.EmailConfirmed,
                        u.InvitedAt,
                        RevocationId = db.Set<OwnershipRevocation>()
                            .Where(r => r.UserId == u.Id).Select(r => (Guid?)r.LockId).FirstOrDefault()
                    })
                    .SingleOrDefaultAsync(ct);
                if (nominee is not { EmailConfirmed: true, InvitedAt: null })
                {
                    return WorkspaceWriteOutcome.Missing;
                }

                var offer = await db.Set<WorkspaceOwnerOffer>()
                    .Where(o => o.TenantId == tenantId && o.Id == offerId)
                    .Select(o => new { o.UserId, o.ExpectedRevocationId, o.Kind, o.ExpiresAt })
                    .SingleOrDefaultAsync(ct);
                if (offer is null || offer.UserId != nomineeId || offer.ExpectedRevocationId != nominee.RevocationId
                    || offer.ExpiresAt <= timeProvider.GetUtcNow().UtcDateTime)
                {
                    return WorkspaceWriteOutcome.Missing;
                }

                var status = await db.Set<Workspace>()
                    .Where(w => w.Id == tenantId)
                    .Select(w => (WorkspaceStatus?)w.Status)
                    .SingleOrDefaultAsync(ct);
                var statusMatches = (offer.Kind, status) switch
                {
                    (OwnerOfferKind.FirstOwner, WorkspaceStatus.Pending) => true,
                    (OwnerOfferKind.Recovery, WorkspaceStatus.Active or WorkspaceStatus.Suspended) => true,
                    _ => false
                };
                if (!statusMatches
                    || await WorkspaceAuthorityReader.RecoverableOwners(db).AnyAsync(m => m.TenantId == tenantId, ct))
                {
                    return WorkspaceWriteOutcome.Missing;
                }

                var existing = await db.Set<WorkspaceMembership>()
                    .Where(m => m.TenantId == tenantId && m.UserId == nomineeId)
                    .Select(m => new { m.Id, m.IsSuspended, m.IsOwner })
                    .SingleOrDefaultAsync(ct);
                if (existing is { IsSuspended: true } or { IsOwner: true })
                {
                    return WorkspaceWriteOutcome.Missing;
                }

                var membershipId = existing?.Id ?? newMembershipId;

                // No other owner is recoverable here. The approval check constraint requires the approval to go with
                // ownership, and suspension keeps a demoted owner out until someone in the workspace decides otherwise.
                var now = timeProvider.GetUtcNow().UtcDateTime;
                await db.Database.ExecuteSqlAsync($"""
                    WITH replaced AS (
                        UPDATE auth."WorkspaceMemberships"
                        SET "Owner" = false, "OwnerApprovedAfterLockId" = NULL, "Suspended" = true, "SuspendedByDelegate" = false
                        WHERE "TenantId" = {tenantId} AND "Owner" AND "Id" <> {membershipId}
                        RETURNING "Id"
                    )
                    INSERT INTO audit."WorkspaceAuditEvents"
                        ("TenantId", "Id", "ActorMembershipId", "Action", "TargetId", "OccurredAt")
                    SELECT {tenantId}, pg_catalog.gen_random_uuid(), {membershipId}, 'workspace.owner_replaced', "Id", {now}
                    FROM replaced
                    """, ct);

                if (existing is null)
                {
                    await db.Database.ExecuteSqlAsync($"""
                        INSERT INTO auth."WorkspaceMemberships"
                            ("TenantId", "Id", "UserId", "Owner", "OwnerApprovedAfterLockId", "Suspended")
                        VALUES ({tenantId}, {membershipId}, {nomineeId}, true, {nominee.RevocationId}, false)
                        """, ct);
                }
                else if (await db.Set<WorkspaceMembership>()
                    .Where(m => m.TenantId == tenantId && m.Id == membershipId && !m.IsSuspended)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(m => m.IsOwner, true)
                        .SetProperty(m => m.OwnerApprovedAfterLockId, nominee.RevocationId), ct) != 1)
                {
                    throw new InvalidOperationException("The locked nominee membership was not promoted.");
                }

                // A policy or trigger may suppress an update. Do not consume the offer or record a
                // successful recovery unless the nominated membership is now the sole owner.
                var owners = await db.Set<WorkspaceMembership>()
                    .Where(m => m.TenantId == tenantId && m.IsOwner)
                    .Select(m => new { m.Id, m.UserId, m.IsSuspended, m.OwnerApprovedAfterLockId })
                    .ToListAsync(ct);
                if (owners.Count != 1 || owners[0].Id != membershipId || owners[0].UserId != nomineeId
                    || owners[0].IsSuspended || owners[0].OwnerApprovedAfterLockId != nominee.RevocationId)
                {
                    throw new InvalidOperationException("The ownership change was not stored.");
                }

                if (offer.Kind == OwnerOfferKind.FirstOwner && await db.Set<Workspace>()
                    .Where(w => w.Id == tenantId && w.Status == WorkspaceStatus.Pending)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(w => w.Status, WorkspaceStatus.Active), ct) != 1)
                {
                    throw new InvalidOperationException("The locked pending workspace was not activated.");
                }

                if (await db.Set<WorkspaceOwnerOffer>()
                    .Where(o => o.TenantId == tenantId && o.Id == offerId)
                    .ExecuteDeleteAsync(ct) != 1)
                {
                    throw new InvalidOperationException("The locked owner offer was not removed.");
                }

                await db.AppendWorkspaceAuditAsync(tenantId, offerId, membershipId, AcceptedAction, now, ct);

                try
                {
                    await transaction.CommitAsync(CancellationToken.None);
                }
                catch (Exception exception)
                {
                    // Not transient by type, so the execution strategy never repeats a write that may have committed.
                    throw new WorkspaceWriteOutcomeUnknownException(exception);
                }

                return WorkspaceWriteOutcome.Success;
            }
        }
    }
}
