using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Identity;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>Account-only navigation and acceptance of addressed offers. Only acceptance enters a workspace transaction.</summary>
internal sealed class WorkspaceDirectory(MyProjectDbContext db, IUserContext user, TimeProvider timeProvider,
    IHttpContextAccessor http) : IWorkspaceDirectory
{
    /// <inheritdoc />
    public Task<IReadOnlyList<WorkspaceDestination>> ListMineAsync(CancellationToken cancellationToken) =>
        ReadAsync<WorkspaceDestination>(LoadAsync, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<OwnershipOffer>> ListOwnerOffersAsync(CancellationToken cancellationToken) =>
        ReadAsync<OwnershipOffer>(LoadOffersAsync, cancellationToken);

    /// <inheritdoc />
    public async Task<WorkspaceWriteOutcome> AcceptAsync(Guid offerId, CancellationToken cancellationToken)
    {
        if (offerId == Guid.Empty || http.HttpContext?.Features.Get<ValidatedSession>() is not { } session
            || session.UserId != user.AuthenticatedUserId)
        {
            return WorkspaceWriteOutcome.Missing;
        }

        // Resolve the workspace only from the recipient's inbox. End that read-only account
        // transaction before entering a workspace transaction and revalidating under lock.
        // The kind only selects the redemption. Each one locks and checks the kind again.
        var offers = await ReadAsync((accountId, ct) => db.Set<WorkspaceOwnerOffer>()
            .Where(o => o.UserId == accountId && o.Id == offerId)
            .Select(o => new { o.TenantId, o.Kind }).Take(2).ToListAsync(ct), cancellationToken);
        return offers.Count != 1 ? WorkspaceWriteOutcome.Missing
            : offers[0].Kind == OwnerOfferKind.Transfer
                ? await db.AcceptOwnerTransferAsync(offers[0].TenantId, offerId, session, timeProvider, cancellationToken)
                : await db.AcceptOwnerOfferAsync(offers[0].TenantId, offerId, session, timeProvider, cancellationToken);
    }

    private async Task<IReadOnlyList<T>> ReadAsync<T>(Func<Guid, CancellationToken, Task<List<T>>> load,
        CancellationToken cancellationToken)
    {
        var accountId = user.AuthenticatedUserId;
        if (!db.Database.IsRelational())
        {
            return await load(accountId, cancellationToken);
        }

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await DirectoryTransaction.BindAccountReadAsync(db, accountId, ct);
            var results = await load(accountId, ct);
            await transaction.CommitAsync(ct);
            return results;
        }, cancellationToken);
    }

    private Task<List<OwnershipOffer>> LoadOffersAsync(Guid accountId, CancellationToken ct)
    {
        var now = timeProvider.GetUtcNow().UtcDateTime;
        return (from offer in db.Set<WorkspaceOwnerOffer>()
                join account in db.Users on offer.UserId equals account.Id
                where offer.UserId == accountId && offer.ExpiresAt > now
                      && db.Set<WorkspaceInstallation>().Any(i => i.Multiple || i.DefaultWorkspaceId == offer.TenantId)
                      && !db.Set<WorkspaceMembership>().Any(m => m.TenantId == offer.TenantId
                          && m.UserId == accountId && (m.IsSuspended || m.IsOwner))
                      && (offer.Kind == OwnerOfferKind.Transfer
                          || !PlatformOperatorGuard.OperatorAssignments(db).Any(r => r.UserId == accountId))
                      && (offer.Kind != OwnerOfferKind.Transfer
                          || db.Set<Workspace>().Any(w => w.Id == offer.TenantId && w.Status == WorkspaceStatus.Active))
                      && account.EmailConfirmed && account.InvitedAt == null
                      && !db.Set<AdministrativeLock>().Any(l => l.UserId == accountId)
                      && offer.ExpectedRevocationId == db.Set<OwnershipRevocation>()
                          .Where(r => r.UserId == accountId).Select(r => (Guid?)r.LockId).FirstOrDefault()
                orderby offer.ExpiresAt, offer.Id
                select new OwnershipOffer(offer.Id, offer.TenantId, offer.WorkspaceName,
                    offer.Kind == OwnerOfferKind.Recovery, offer.ExpiresAt, offer.Kind == OwnerOfferKind.Transfer))
            .ToListAsync(ct);
    }

    private Task<List<WorkspaceDestination>> LoadAsync(Guid accountId, CancellationToken ct)
    {
        // An owner can see their own approval. Non-owners cannot inspect anyone else's approval.
        // Admission separately enforces a workspace freeze before returning any workspace data.
        var approved = WorkspaceAuthorityReader.RecoverableOwners(db).Where(owner => owner.UserId == accountId);
        return (from member in db.Set<WorkspaceMembership>()
                join workspace in db.Set<Workspace>() on member.TenantId equals workspace.Id
                from installation in db.Set<WorkspaceInstallation>()
                where member.UserId == accountId && !member.IsSuspended && workspace.Status == WorkspaceStatus.Active
                      && !db.Set<AdministrativeLock>().Any(l => l.UserId == accountId)
                      && (installation.Multiple || installation.DefaultWorkspaceId == workspace.Id)
                      && (!member.IsOwner || approved.Any(owner => owner.TenantId == member.TenantId && owner.Id == member.Id))
                orderby workspace.Name, workspace.Id
                select new WorkspaceDestination(workspace.Id, workspace.Name, !installation.Multiple)).ToListAsync(ct);
    }
}
