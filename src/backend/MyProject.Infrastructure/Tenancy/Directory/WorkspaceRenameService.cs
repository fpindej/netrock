using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Audit;

namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>Renames the routed workspace through a live owner membership.</summary>
internal sealed class WorkspaceRenameService(
    MyProjectDbContext db,
    TimeProvider timeProvider,
    WorkspaceAdmission admission,
    IHttpContextAccessor http) : IWorkspaceSettings
{
    /// <inheritdoc />
    public Task<WorkspaceWriteOutcome> RenameAsync(Guid tenantId, Guid expectedMembershipId, string name,
        CancellationToken cancellationToken = default)
    {
        if (http.HttpContext?.Features.Get<ValidatedSession>() is not { } session
            || admission.Authority is not { } member || member.TenantId != tenantId || member.UserId != session.UserId)
        {
            return Task.FromResult(WorkspaceWriteOutcome.Missing);
        }

        if (!member.IsOwner || member.MembershipId != expectedMembershipId)
        {
            return Task.FromResult(WorkspaceWriteOutcome.Forbidden);
        }

        if (!WorkspaceName.IsValid(name))
        {
            throw new ArgumentException("Invalid workspace display name.", nameof(name));
        }

        var eventId = Guid.NewGuid();
        return db.ExecuteWorkspaceWriteAsync(tenantId, member.MembershipId, session, timeProvider,
            authority => authority.IsOwner, ApplyAsync, cancellationToken);

        async Task<bool> ApplyAsync(CancellationToken ct)
        {
            // The workspace row is already locked. Repeating the same PUT must not create another event.
            var changed = await db.Set<Workspace>()
                .Where(w => w.Id == tenantId && w.Status == WorkspaceStatus.Active && w.Name != name)
                .ExecuteUpdateAsync(setters => setters.SetProperty(w => w.Name, name), ct);
            if (changed == 0)
            {
                return await db.Set<Workspace>().AnyAsync(w =>
                    w.Id == tenantId && w.Status == WorkspaceStatus.Active && w.Name == name, ct);
            }

            await db.AppendWorkspaceAuditAsync(tenantId, eventId, member.MembershipId,
                "workspace.renamed", timeProvider.GetUtcNow().UtcDateTime, ct);
            return true;
        }
    }
}
