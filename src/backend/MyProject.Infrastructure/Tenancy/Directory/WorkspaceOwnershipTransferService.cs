using System.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Audit;

namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>
/// Database-backed <see cref="IWorkspaceOwnershipTransfer"/>. Each attempt of the retrying execution strategy begins a
/// fresh READ COMMITTED transaction bound to the one workspace (an offer binds nomination statements, a withdrawal only
/// the exact offer), bounds every lock wait and takes, in this order: the caller's and, for an offer, the recipient's
/// accounts sorted by ID (<c>FOR NO KEY UPDATE</c>, which holds off administrative locks, deletion, stamp and email
/// changes), the caller's session (<c>FOR SHARE</c>), the workspace (<c>FOR NO KEY UPDATE</c>), its offer
/// (<c>FOR UPDATE</c>) and the caller's and recipient's memberships in <c>Id</c> order (<c>FOR SHARE</c>). No account row
/// is locked after the workspace.
/// <para>
/// The locks decide nothing. After the last wait, separate statements read the session, the caller's workspace
/// authority, the recipient and the offer, each from a snapshot that includes everything committed while the attempt
/// waited. The clock is read after the last wait too.
/// </para>
/// <para>
/// Every decision appends a workspace receipt in the same transaction and nothing to the global audit log: an offer's
/// receipt shares its identifier, names the caller's membership as actor and the recipient's as target.
/// </para>
/// </summary>
internal sealed class WorkspaceOwnershipTransferService(
    MyProjectDbContext db,
    TimeProvider timeProvider,
    WorkspaceAdmission admission,
    IHttpContextAccessor http) : IWorkspaceOwnershipTransfer
{
    /// <summary>The receipt of an offered transfer, sharing the offer's identifier.</summary>
    internal const string OfferedAction = "workspace.owner_transfer_offered";

    /// <summary>The receipt of a withdrawn or replaced transfer. Its target is the removed offer.</summary>
    internal const string WithdrawnAction = "workspace.owner_transfer_withdrawn";

    /// <inheritdoc />
    public async Task<OwnershipTransferView> ReadAsync(Guid tenantId, Guid expectedMembershipId,
        CancellationToken cancellationToken = default)
    {
        if (http.HttpContext?.Features.Get<ValidatedSession>() is not { } session
            || admission.Authority is not { } member || member.TenantId != tenantId || member.UserId != session.UserId)
        {
            return new OwnershipTransferView(OwnershipTransferOutcome.Missing);
        }

        return await db.ReadWorkspaceSnapshotAsync(tenantId, session, timeProvider, async (caller, ct) =>
        {
            if (caller is null)
            {
                return new OwnershipTransferView(OwnershipTransferOutcome.Missing);
            }
            if (!member.IsOwner || !caller.IsOwner || caller.MembershipId != expectedMembershipId
                || member.MembershipId != expectedMembershipId)
            {
                return new OwnershipTransferView(OwnershipTransferOutcome.Forbidden);
            }

            await DirectoryTransaction.BindTransferReadAsync(db, tenantId, ct);
            var offer = await db.Set<WorkspaceOwnerOffer>().AsNoTracking()
                .SingleOrDefaultAsync(o => o.TenantId == tenantId && o.Kind == OwnerOfferKind.Transfer, ct);
            var pending = offer is null ? null : new PendingOwnershipTransfer(offer.Id,
                offer.RecipientMembershipId ?? throw new InvalidOperationException("A transfer must have a recipient."),
                offer.ExpiresAt, offer.NominatingMembershipId == expectedMembershipId,
                await CanReplaceAsync(offer, expectedMembershipId, timeProvider.GetUtcNow().UtcDateTime, ct));
            return new OwnershipTransferView(OwnershipTransferOutcome.Success, pending);
        }, cancellationToken);
    }

    private async Task<bool> CanReplaceAsync(WorkspaceOwnerOffer offer, Guid callerId, DateTime now, CancellationToken ct) =>
        offer.Kind == OwnerOfferKind.Transfer
        && (offer.NominatingMembershipId == callerId || offer.ExpiresAt <= now
            || !await WorkspaceAuthorityReader.RecoverableOwners(db).AnyAsync(m =>
                m.TenantId == offer.TenantId && m.Id == offer.NominatingMembershipId, ct));

    /// <inheritdoc />
    public Task<OwnershipTransferResult> OfferAsync(Guid tenantId, Guid expectedMembershipId,
        Guid recipientMembershipId, ExpectedOwnerOffer expected, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(expected);
        if (recipientMembershipId == Guid.Empty || recipientMembershipId == expectedMembershipId)
        {
            return Task.FromResult(new OwnershipTransferResult(OwnershipTransferOutcome.RecipientIneligible));
        }

        // Generated once, so every attempt writes the same identities.
        var offerId = Guid.NewGuid();
        var withdrawnId = Guid.NewGuid();
        return RunAsync(tenantId, expectedMembershipId, bindOfferId: null, recipientMembershipId,
            async (caller, recipient, ct) =>
            {
                if (recipient is null)
                {
                    return new OwnershipTransferResult(OwnershipTransferOutcome.RecipientIneligible);
                }

                var current = await db.Set<WorkspaceOwnerOffer>().AsNoTracking().Where(o => o.TenantId == tenantId)
                    .SingleOrDefaultAsync(ct);
                if (current?.Id != expected.OfferId)
                {
                    return new OwnershipTransferResult(OwnershipTransferOutcome.Conflict);
                }

                var now = timeProvider.GetUtcNow().UtcDateTime;
                if (current is not null)
                {
                    // Never a platform nomination. Another owner's transfer only once it can no longer be accepted.
                    if (!await CanReplaceAsync(current, caller.MembershipId, now, ct) || await db.Set<WorkspaceOwnerOffer>()
                            .Where(o => o.TenantId == tenantId && o.Id == current.Id).ExecuteDeleteAsync(ct) != 1)
                    {
                        return new OwnershipTransferResult(OwnershipTransferOutcome.Conflict);
                    }

                    await db.AppendWorkspaceAuditAsync(tenantId, withdrawnId, caller.MembershipId, WithdrawnAction,
                        now, ct, current.Id);
                }

                var name = await db.Set<Workspace>().Where(w => w.Id == tenantId).Select(w => w.Name).SingleAsync(ct);

                // The receipt first: the offer's foreign key requires it.
                await db.AppendWorkspaceAuditAsync(tenantId, offerId, caller.MembershipId, OfferedAction, now, ct,
                    recipientMembershipId);
                db.Add(new WorkspaceOwnerOffer
                {
                    TenantId = tenantId,
                    Id = offerId,
                    UserId = recipient.UserId,
                    ExpectedRevocationId = recipient.RevocationId,
                    WorkspaceName = name,
                    Kind = OwnerOfferKind.Transfer,
                    ExpiresAt = now + WorkspaceProvisioningService.OfferLifetime,
                    NominatingMembershipId = caller.MembershipId,
                    RecipientMembershipId = recipientMembershipId,
                    NominatorRevocationId = await db.Set<OwnershipRevocation>().Where(r => r.UserId == caller.UserId)
                        .Select(r => (Guid?)r.LockId).SingleOrDefaultAsync(ct)
                });
                await db.SaveChangesAsync(ct);
                return new OwnershipTransferResult(OwnershipTransferOutcome.Success, offerId);
            }, cancellationToken);
    }

    /// <inheritdoc />
    public Task<OwnershipTransferResult> WithdrawAsync(Guid tenantId, Guid expectedMembershipId, Guid offerId,
        CancellationToken cancellationToken = default)
    {
        if (offerId == Guid.Empty)
        {
            return Task.FromResult(new OwnershipTransferResult(OwnershipTransferOutcome.Conflict));
        }

        var eventId = Guid.NewGuid();
        return RunAsync(tenantId, expectedMembershipId, offerId, recipientMembershipId: null, async (caller, _, ct) =>
        {
            // Only the exact offer is visible in this binding. Another owner's transfer is theirs to withdraw.
            if (await db.Set<WorkspaceOwnerOffer>()
                    .Where(o => o.TenantId == tenantId && o.Id == offerId && o.Kind == OwnerOfferKind.Transfer
                        && o.NominatingMembershipId == caller.MembershipId)
                    .ExecuteDeleteAsync(ct) != 1)
            {
                return new OwnershipTransferResult(OwnershipTransferOutcome.Conflict);
            }

            await db.AppendWorkspaceAuditAsync(tenantId, eventId, caller.MembershipId, WithdrawnAction,
                timeProvider.GetUtcNow().UtcDateTime, ct, offerId);
            return new OwnershipTransferResult(OwnershipTransferOutcome.Success, offerId);
        }, cancellationToken);
    }

    /// <summary>
    /// Runs <paramref name="decide"/> in one locked, revalidated attempt per execution strategy attempt and commits only
    /// on success. The decision receives the caller's current owner authority and, for an offer, the eligible recipient
    /// or <c>null</c>.
    /// </summary>
    private async Task<OwnershipTransferResult> RunAsync(Guid tenantId, Guid expectedMembershipId, Guid? bindOfferId,
        Guid? recipientMembershipId, Func<WorkspaceAuthority, Recipient?, CancellationToken, Task<OwnershipTransferResult>> decide,
        CancellationToken cancellationToken)
    {
        if (!db.Database.IsRelational() || db.Database.CurrentTransaction is not null)
        {
            throw new InvalidOperationException("An ownership transfer needs a relational database and its own transaction.");
        }

        if (http.HttpContext?.Features.Get<ValidatedSession>() is not { } session
            || session.UserId == Guid.Empty || session.SessionId == Guid.Empty || tenantId == Guid.Empty
            || admission.Authority is not { } member || member.TenantId != tenantId || member.UserId != session.UserId)
        {
            return new OwnershipTransferResult(OwnershipTransferOutcome.Missing);
        }

        if (!member.IsOwner || member.MembershipId != expectedMembershipId)
        {
            return new OwnershipTransferResult(OwnershipTransferOutcome.Forbidden);
        }

        try
        {
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
            {
                try
                {
                    return await AttemptAsync(ct);
                }
                catch (Exception exception) when (PlatformOperatorGuard.IsLockTimeout(exception))
                {
                    // The attempt rolled back before any commit, so the caller may repeat the request.
                    return new OwnershipTransferResult(OwnershipTransferOutcome.Busy);
                }
            }, cancellationToken);
        }
        finally
        {
            db.ChangeTracker.Clear();
        }

        async Task<OwnershipTransferResult> AttemptAsync(CancellationToken ct)
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            if (bindOfferId is { } offerId)
            {
                await DirectoryTransaction.BindAcceptanceAsync(db, tenantId, offerId, ct);
            }
            else
            {
                await DirectoryTransaction.BindNominationAsync(db, tenantId, ct);
            }

            await db.Database.ExecuteSqlRawAsync(WorkspaceWriteTransaction.LockTimeoutSql, ct);

            // Unlocked, only to learn which account to lock. Read again after the last wait.
            var recipientId = recipientMembershipId is { } target
                ? await db.Set<WorkspaceMembership>().Where(m => m.TenantId == tenantId && m.Id == target)
                    .Select(m => (Guid?)m.UserId).SingleOrDefaultAsync(ct)
                : null;
            var accounts = new[] { session.UserId, recipientId ?? session.UserId }.Distinct().ToArray();
            var memberships = new[] { expectedMembershipId, recipientMembershipId ?? expectedMembershipId };

            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM auth."Users" WHERE "Id" = ANY({accounts}) ORDER BY "Id" FOR NO KEY UPDATE""", ct);
            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM auth."Sessions" WHERE "Id" = {session.SessionId} FOR SHARE""", ct);
            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM auth."Workspaces" WHERE "Id" = {tenantId} FOR NO KEY UPDATE""", ct);
            await db.Database.ExecuteSqlAsync(
                $"""SELECT 1 FROM auth."WorkspaceOwnerOffers" WHERE "TenantId" = {tenantId} FOR UPDATE""", ct);
            await db.Database.ExecuteSqlAsync($"""
                SELECT 1 FROM auth."WorkspaceMemberships" WHERE "TenantId" = {tenantId} AND "Id" = ANY({memberships})
                ORDER BY "Id" FOR SHARE
                """, ct);

            if (!await db.IsSessionCurrentAsync(session, timeProvider, ct))
            {
                return new OwnershipTransferResult(OwnershipTransferOutcome.Missing);
            }

            // A live owner through the exact membership: recoverable, unsuspended, unlocked, in an active workspace.
            var caller = await db.ReadBoundWorkspaceAuthorityAsync(session.UserId, tenantId, ct);
            if (caller is null || caller.TenantId != tenantId || caller.UserId != session.UserId)
            {
                return new OwnershipTransferResult(OwnershipTransferOutcome.Missing);
            }

            if (!caller.IsOwner || caller.MembershipId != expectedMembershipId)
            {
                return new OwnershipTransferResult(OwnershipTransferOutcome.Forbidden);
            }

            if (recipientMembershipId.HasValue && !await db.HasRecentSignInAsync(session, timeProvider, ct))
            {
                return new OwnershipTransferResult(OwnershipTransferOutcome.ReauthenticationRequired);
            }

            var recipient = recipientMembershipId is { } recipientMembership && recipientId is { } locked
                ? await ReadRecipientAsync(tenantId, recipientMembership, locked, caller.MembershipId, ct)
                : null;
            var result = await decide(caller, recipient, ct);
            if (result.Outcome != OwnershipTransferOutcome.Success)
            {
                return result;
            }

            try
            {
                await transaction.CommitAsync(CancellationToken.None);
            }
            catch (Exception exception)
            {
                // Not transient by type, so the execution strategy never repeats a decision that may have committed.
                throw new WorkspaceWriteOutcomeUnknownException(exception);
            }

            return result;
        }
    }

    /// <summary>
    /// The recipient with their latest ownership revocation, or <c>null</c> unless the membership still belongs to the
    /// locked account, is not the caller's, is unsuspended and not an owner, and the account is verified, not invited
    /// and not administratively locked.
    /// </summary>
    private async Task<Recipient?> ReadRecipientAsync(Guid tenantId, Guid membershipId, Guid userId,
        Guid callerMembershipId, CancellationToken ct)
    {
        var eligible = membershipId != callerMembershipId && await (
            from m in db.Set<WorkspaceMembership>()
            join u in db.Users on m.UserId equals u.Id
            where m.TenantId == tenantId && m.Id == membershipId && m.UserId == userId && !m.IsSuspended && !m.IsOwner
                && u.EmailConfirmed && u.InvitedAt == null && !db.Set<AdministrativeLock>().Any(l => l.UserId == u.Id)
            select m).AnyAsync(ct);
        if (!eligible)
        {
            return null;
        }

        var revocation = await db.Set<OwnershipRevocation>().Where(r => r.UserId == userId)
            .Select(r => (Guid?)r.LockId).SingleOrDefaultAsync(ct);
        return new Recipient(userId, revocation);
    }

    /// <summary>An eligible recipient.</summary>
    /// <param name="UserId">The recipient's account, locked by this attempt.</param>
    /// <param name="RevocationId">Latest ownership revocation, or <c>null</c> for a never-locked account.</param>
    private sealed record Recipient(Guid UserId, Guid? RevocationId);
}
