using Microsoft.EntityFrameworkCore;
using MyProject.Application.Identity;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>Account-only navigation. Never reads other memberships or opens a workspace scope.</summary>
internal sealed class WorkspaceDirectory(MyProjectDbContext db, IUserContext user, TimeProvider timeProvider) : IWorkspaceDirectory
{
    /// <inheritdoc />
    public Task<IReadOnlyList<WorkspaceDestination>> ListMineAsync(CancellationToken cancellationToken) =>
        ReadAsync<WorkspaceDestination>(LoadAsync, cancellationToken);

    /// <inheritdoc />
    public Task<IReadOnlyList<OwnershipOffer>> ListOwnerOffersAsync(CancellationToken cancellationToken) =>
        ReadAsync<OwnershipOffer>(LoadOffersAsync, cancellationToken);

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
                      && account.EmailConfirmed && account.InvitedAt == null
                      && !db.Set<AdministrativeLock>().Any(l => l.UserId == accountId)
                      && offer.ExpectedRevocationId == db.Set<OwnershipRevocation>()
                          .Where(r => r.UserId == accountId).Select(r => (Guid?)r.LockId).FirstOrDefault()
                orderby offer.ExpiresAt, offer.Id
                select new OwnershipOffer(offer.Id, offer.TenantId, offer.WorkspaceName,
                    offer.Kind == OwnerOfferKind.Recovery, offer.ExpiresAt)).ToListAsync(ct);
    }

    private Task<List<WorkspaceDestination>> LoadAsync(Guid accountId, CancellationToken ct)
    {
        // An owner can see their own approval. Non-owners cannot inspect anyone else's approval.
        // Admission separately enforces a workspace freeze before returning any workspace data.
        var approved = WorkspaceAuthorityReader.RecoverableOwners(db).Where(owner => owner.UserId == accountId);
        return (from member in db.Set<WorkspaceMembership>()
                join workspace in db.Set<Workspace>() on member.TenantId equals workspace.Id
                where member.UserId == accountId && !member.IsSuspended && workspace.Status == WorkspaceStatus.Active
                      && !db.Set<AdministrativeLock>().Any(l => l.UserId == accountId)
                      && (!member.IsOwner || approved.Any(owner => owner.TenantId == member.TenantId && owner.Id == member.Id))
                orderby workspace.Name, workspace.Id
                select new WorkspaceDestination(workspace.Id, workspace.Name)).ToListAsync(ct);
    }
}
