using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;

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

        return db.ExecuteWorkspaceWriteAsync(tenantId, member.MembershipId, session, timeProvider,
            authority => authority.IsOwner,
            async ct => await db.Set<Workspace>()
                .Where(w => w.Id == tenantId && w.Status == WorkspaceStatus.Active)
                .ExecuteUpdateAsync(setters => setters.SetProperty(w => w.Name, name), ct) == 1,
            cancellationToken);
    }
}
