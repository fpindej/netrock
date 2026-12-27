using System.Data;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Audit;

namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>
/// Redeems an owner's <see cref="OwnerOfferKind.Transfer"/> for its recipient in one workspace-scoped transaction, the
/// transfer sibling of <see cref="WorkspaceOwnerAcceptance"/>. Each attempt of the retrying execution strategy begins a
/// fresh READ COMMITTED transaction bound to the exact offer and bounds every lock wait. It first reads which account
/// holds the nominating membership, then takes, in this order: the recipient's and the nominating owner's accounts sorted
/// by ID (<c>FOR NO KEY UPDATE</c>, which holds off administrative locks, deletion, stamp and email changes), the
/// recipient's session (<c>FOR SHARE</c>), the workspace (<c>FOR NO KEY UPDATE</c>), the exact offer
/// (<c>FOR UPDATE</c>) and both memberships in <c>Id</c> order (<c>FOR UPDATE</c>). No account row is locked after the
/// workspace.
/// <para>
/// The lock statements decide nothing. After the last wait, separate statements read the session, the recipient, the
/// offer, the workspace and both memberships. The nominating membership must still be a recoverable owner held by the
/// account that was locked, with the same latest ownership revocation as at the offer, and the recipient membership must be
/// the exact unsuspended, non-owner membership named by the offer. Every rejection is
/// <see cref="WorkspaceWriteOutcome.Missing"/>.
/// </para>
/// <para>
/// Acceptance promotes only the recipient membership, with the recipient's current revocation receipt, and demotes only
/// the nominating membership to an ordinary, unsuspended membership without approval. Other owners, role assignments and
/// the workspace status are never touched. The offer is deleted, and two workspace receipts record the acceptance and
/// the demotion, all in the same transaction.
/// </para>
/// </summary>
internal static class WorkspaceOwnerTransferAcceptance
{
    /// <summary>The receipt action of an accepted transfer. Its target is the offer, whose receipt names both members.</summary>
    internal const string AcceptedAction = "workspace.owner_transfer_accepted";

    /// <summary>The receipt action that demotes the consenting owner. Its target is the demoted membership.</summary>
    internal const string DemotedAction = "workspace.owner_transfer_demoted";

    /// <param name="db">A unit of work without an open transaction.</param>
    extension(MyProjectDbContext db)
    {
        /// <summary>Locks, revalidates both members, the offer and the workspace, transfers ownership and commits.</summary>
        /// <param name="tenantId">The workspace resolved from the recipient's inbox, never a value from a request body.</param>
        /// <param name="offerId">The transfer being accepted, also the identifier of its offer receipt.</param>
        /// <param name="session">The current request's validated session, which must be the recipient's.</param>
        /// <param name="timeProvider">Clock for session and offer expiry, read after every wait.</param>
        /// <param name="cancellationToken">Cancels waits before the commit. The commit itself is not cancellable.</param>
        /// <returns>
        /// <see cref="WorkspaceWriteOutcome.Success"/>, <see cref="WorkspaceWriteOutcome.Missing"/> for any invalid or
        /// stale request, or <see cref="WorkspaceWriteOutcome.Busy"/> when a lock wait timed out before any commit.
        /// </returns>
        /// <exception cref="WorkspaceWriteOutcomeUnknownException">The commit failed and may have succeeded.</exception>
        public async Task<WorkspaceWriteOutcome> AcceptOwnerTransferAsync(Guid tenantId, Guid offerId,
            ValidatedSession session, TimeProvider timeProvider, CancellationToken cancellationToken)
        {
            if (!db.Database.IsRelational() || db.Database.CurrentTransaction is not null)
            {
                throw new InvalidOperationException("Owner transfer needs a relational database and its own transaction.");
            }

            if (tenantId == Guid.Empty || offerId == Guid.Empty || session.UserId == Guid.Empty
                || session.SessionId == Guid.Empty)
            {
                return WorkspaceWriteOutcome.Missing;
            }

            // Fixed across attempts, so a retried attempt writes the same receipts.
            var acceptedId = Guid.NewGuid();
            var demotedId = Guid.NewGuid();
            var recipientId = session.UserId;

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

                // Unlocked, only to learn which accounts to lock. Everything is read again after the last wait.
                var named = await (
                    from o in db.Set<WorkspaceOwnerOffer>()
                    join m in db.Set<WorkspaceMembership>()
                        on new { o.TenantId, Id = o.NominatingMembershipId } equals new { m.TenantId, Id = (Guid?)m.Id }
                    where o.TenantId == tenantId && o.Id == offerId && o.Kind == OwnerOfferKind.Transfer
                    select new { NominatingMembershipId = m.Id, NominatorId = m.UserId, o.RecipientMembershipId })
                    .SingleOrDefaultAsync(ct);
                if (named is not { RecipientMembershipId: { } recipientMembershipId } || named.NominatorId == recipientId)
                {
                    return WorkspaceWriteOutcome.Missing;
                }

                var nominatorId = named.NominatorId;
                var nominatingMembershipId = named.NominatingMembershipId;
                var accounts = new[] { recipientId, nominatorId };
                var memberships = new[] { nominatingMembershipId, recipientMembershipId };

                await db.Database.ExecuteSqlAsync(
                    $"""SELECT 1 FROM auth."Users" WHERE "Id" = ANY({accounts}) ORDER BY "Id" FOR NO KEY UPDATE""", ct);
                await db.Database.ExecuteSqlAsync(
                    $"""SELECT 1 FROM auth."Sessions" WHERE "Id" = {session.SessionId} FOR SHARE""", ct);
                await db.Database.ExecuteSqlAsync(
                    $"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = {tenantId} FOR NO KEY UPDATE""", ct);
                await db.Database.ExecuteSqlAsync($"""
                    SELECT 1 FROM auth."WorkspaceOwnerOffers" WHERE "TenantId" = {tenantId} AND "Id" = {offerId}
                    FOR UPDATE
                    """, ct);
                await db.Database.ExecuteSqlAsync($"""
                    SELECT 1 FROM auth."WorkspaceMemberships" WHERE "TenantId" = {tenantId} AND "Id" = ANY({memberships})
                    ORDER BY "Id" FOR UPDATE
                    """, ct);

                if (!await db.IsSessionCurrentAsync(session, timeProvider, ct))
                {
                    return WorkspaceWriteOutcome.Missing;
                }

                var recipient = await db.Users
                    .Where(u => u.Id == recipientId)
                    .Select(u => new
                    {
                        u.EmailConfirmed,
                        u.InvitedAt,
                        RevocationId = db.Set<OwnershipRevocation>()
                            .Where(r => r.UserId == u.Id).Select(r => (Guid?)r.LockId).FirstOrDefault()
                    })
                    .SingleOrDefaultAsync(ct);
                if (recipient is not { EmailConfirmed: true, InvitedAt: null })
                {
                    return WorkspaceWriteOutcome.Missing;
                }

                var now = timeProvider.GetUtcNow().UtcDateTime;
                var offer = await db.Set<WorkspaceOwnerOffer>()
                    .Where(o => o.TenantId == tenantId && o.Id == offerId)
                    .Select(o => new
                    {
                        o.UserId,
                        o.ExpectedRevocationId,
                        o.Kind,
                        o.ExpiresAt,
                        o.NominatingMembershipId,
                        o.RecipientMembershipId,
                        o.NominatorRevocationId
                    })
                    .SingleOrDefaultAsync(ct);
                if (offer is null || offer.Kind != OwnerOfferKind.Transfer || offer.UserId != recipientId
                    || offer.ExpectedRevocationId != recipient.RevocationId || offer.ExpiresAt <= now
                    || offer.NominatingMembershipId != nominatingMembershipId
                    || offer.RecipientMembershipId != recipientMembershipId)
                {
                    return WorkspaceWriteOutcome.Missing;
                }

                if (!await db.Set<Workspace>().AnyAsync(w => w.Id == tenantId && w.Status == WorkspaceStatus.Active, ct)
                    || await db.Set<WorkspaceInstallation>().AnyAsync(i => !i.Multiple && i.DefaultWorkspaceId != tenantId, ct))
                {
                    return WorkspaceWriteOutcome.Missing;
                }

                // The exact membership named by the offer, still the recipient's, unsuspended and not yet an owner.
                if (!await db.Set<WorkspaceMembership>().AnyAsync(m => m.TenantId == tenantId
                        && m.Id == recipientMembershipId && m.UserId == recipientId && !m.IsSuspended && !m.IsOwner, ct))
                {
                    return WorkspaceWriteOutcome.Missing;
                }

                // The consenting owner must still be able to keep the workspace open on their own authority, through
                // the same membership and the account that was locked above.
                if (!await WorkspaceAuthorityReader.RecoverableOwners(db).AnyAsync(m => m.TenantId == tenantId
                        && m.Id == nominatingMembershipId && m.UserId == nominatorId, ct))
                {
                    return WorkspaceWriteOutcome.Missing;
                }

                // Any incident recorded for the nominating owner since the offer invalidates it, even after a later
                // re-approval.
                var nominatorRevocationId = await db.Set<OwnershipRevocation>().Where(r => r.UserId == nominatorId)
                    .Select(r => (Guid?)r.LockId).SingleOrDefaultAsync(ct);
                if (nominatorRevocationId != offer.NominatorRevocationId)
                {
                    return WorkspaceWriteOutcome.Missing;
                }

                if (await db.Set<WorkspaceMembership>()
                    .Where(m => m.TenantId == tenantId && m.Id == recipientMembershipId && m.UserId == recipientId
                        && !m.IsSuspended && !m.IsOwner)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(m => m.IsOwner, true)
                        .SetProperty(m => m.OwnerApprovedAfterLockId, recipient.RevocationId), ct) != 1)
                {
                    throw new InvalidOperationException("The locked recipient membership was not promoted.");
                }

                // The approval check constraint requires the approval to leave with ownership. The demoted owner keeps
                // the membership, its role assignments and its access.
                if (await db.Set<WorkspaceMembership>()
                    .Where(m => m.TenantId == tenantId && m.Id == nominatingMembershipId && m.IsOwner)
                    .ExecuteUpdateAsync(setters => setters
                        .SetProperty(m => m.IsOwner, false)
                        .SetProperty(m => m.OwnerApprovedAfterLockId, (Guid?)null), ct) != 1)
                {
                    throw new InvalidOperationException("The locked nominating membership was not demoted.");
                }

                // A policy or trigger may suppress an update. Do not consume the offer unless the recipient now keeps the
                // workspace open and the consenting owner is no longer an owner.
                var stored = await db.Set<WorkspaceMembership>()
                    .Where(m => m.TenantId == tenantId && (m.Id == recipientMembershipId || m.Id == nominatingMembershipId))
                    .Select(m => new { m.Id, m.IsOwner, m.IsSuspended, m.OwnerApprovedAfterLockId })
                    .ToListAsync(ct);
                if (stored.Count != 2
                    || !stored.Any(m => m is { IsOwner: true, IsSuspended: false } && m.Id == recipientMembershipId
                        && m.OwnerApprovedAfterLockId == recipient.RevocationId)
                    || !stored.Any(m => m is { IsOwner: false, IsSuspended: false, OwnerApprovedAfterLockId: null }
                        && m.Id == nominatingMembershipId)
                    || !await WorkspaceAuthorityReader.RecoverableOwners(db)
                        .AnyAsync(m => m.TenantId == tenantId && m.Id == recipientMembershipId, ct))
                {
                    throw new InvalidOperationException("The ownership transfer was not stored.");
                }

                if (await db.Set<WorkspaceOwnerOffer>()
                    .Where(o => o.TenantId == tenantId && o.Id == offerId)
                    .ExecuteDeleteAsync(ct) != 1)
                {
                    throw new InvalidOperationException("The locked owner transfer was not removed.");
                }

                await db.AppendWorkspaceAuditAsync(tenantId, acceptedId, recipientMembershipId, AcceptedAction, now, ct,
                    offerId);
                await db.AppendWorkspaceAuditAsync(tenantId, demotedId, recipientMembershipId, DemotedAction, now, ct,
                    nominatingMembershipId);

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
