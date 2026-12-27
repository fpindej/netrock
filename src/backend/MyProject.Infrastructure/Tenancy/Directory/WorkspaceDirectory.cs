using Microsoft.EntityFrameworkCore;
using MyProject.Application.Identity;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>Account-only navigation. Never reads other memberships or opens a workspace scope.</summary>
internal sealed class WorkspaceDirectory(MyProjectDbContext db, IUserContext user) : IWorkspaceDirectory
{
    /// <inheritdoc />
    public async Task<IReadOnlyList<WorkspaceDestination>> ListMineAsync(CancellationToken cancellationToken)
    {
        var accountId = user.AuthenticatedUserId;
        if (!db.Database.IsRelational())
        {
            return await LoadAsync(accountId, cancellationToken);
        }

        return await db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await DirectoryTransaction.BindAccountReadAsync(db, accountId, ct);
            var results = await LoadAsync(accountId, ct);
            await transaction.CommitAsync(ct);
            return results;
        }, cancellationToken);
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
