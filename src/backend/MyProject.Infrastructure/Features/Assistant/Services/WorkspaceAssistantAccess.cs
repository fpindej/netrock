using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Assistant.Extensions;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>One live, bounded view of the member's authority and the two assistant switches.</summary>
internal sealed class WorkspaceAssistantGrant(
    WorkspaceAuthority authority, AssistantSetting deployment, AssistantWorkspacePolicy policy,
    AssistantOptions options, AssistantHistoryOptions history)
{
    internal Guid TenantId => authority.TenantId;
    internal Guid MembershipId => authority.MembershipId;
    internal Guid UserId => authority.UserId;
    internal AssistantSetting Deployment => deployment;
    internal Guid PolicyRevision => policy.Revision;
    internal int WorkspaceLimit => Math.Min(policy.WorkspaceLimit, deployment.DeploymentLimit);
    internal int MemberLimit => Math.Min(policy.MemberLimit, deployment.UserLimit);
    internal bool PersonalKeys => policy.PersonalKeysEnabled && options.PersonalKeysOn(deployment.PersonalKeysEnabled)
        && Allows(AppPermissions.Assistant.PersonalKeys);
    internal bool History => policy.HistoryEnabled && history.Enabled && Allows(AppPermissions.Assistant.History);

    internal bool Allows(string permission) => authority.HasPermission(TenantId, UserId, MembershipId, permission);
}

/// <summary>
/// Never accept a role or payer from the client. Pin the original session and membership, then re-read both
/// and the current policy on every snapshot, retry and delivery check. A rejoin cannot revive a running request.
/// </summary>
internal sealed class WorkspaceAssistantAccess(
    MyProjectDbContext db, ITenantContext tenant, WorkspaceAdmission admission, IHttpContextAccessor http,
    IUserContext user, TimeProvider clock, IOptions<AssistantOptions> options, IOptions<AssistantHistoryOptions> history)
{
    private (WorkspaceAuthority Member, ValidatedSession Session)? Current =>
        tenant.Current.TenantId is { } id && admission.Authority is { } member && member.TenantId == id
        && http.HttpContext?.Features.Get<ValidatedSession>() is { } session
        && member.UserId == session.UserId && user.UserId == session.UserId
        && member.HasPermission(id, member.UserId, member.MembershipId, AppPermissions.Assistant.Use)
            ? (member, session) : null;

    internal bool IsAdmitted => Current is not null;

    internal Task<T> ReadAsync<T>(T denied, Func<WorkspaceAssistantGrant, CancellationToken, Task<T>> read,
        CancellationToken ct)
    {
        if (Current is not { } current)
        {
            return Task.FromResult(denied);
        }
        var (member, session) = current;
        return db.ReadWorkspaceSnapshotAsync(member.TenantId, session, clock, async (fresh, token) =>
        {
            if (!Allowed(fresh, member) || await GrantAsync(fresh!, token) is not { } grant)
            {
                return denied;
            }
            return await read(grant, token);
        }, ct);
    }

    internal Task<WorkspaceWriteOutcome> WriteAsync(
        Func<WorkspaceAssistantGrant, CancellationToken, Task<bool>> write, CancellationToken ct)
    {
        if (Current is not { } current)
        {
            return Task.FromResult(WorkspaceWriteOutcome.Missing);
        }
        var (member, session) = current;
        return db.ExecuteMemberDataWriteAsync(member.TenantId, member.MembershipId, session, clock,
            fresh => Allowed(fresh, member), async (fresh, token) =>
            {
                // Workspace policy changes already conflict on the workspace lock. Protect the global switch
                // against changes until this short transaction commits. No provider call inside this lock.
                await db.Database.ExecuteSqlAsync(
                    $"""SELECT 1 FROM "AssistantSettings" WHERE "Id" = {AssistantSetting.SingletonId} FOR SHARE""", token);
                return await GrantAsync(fresh, token) is { } grant && await write(grant, token)
                    && await db.IsSessionCurrentAsync(session, clock, token);
            }, ct);
    }

    private static bool Allowed(WorkspaceAuthority? fresh, WorkspaceAuthority member) =>
        fresh?.HasPermission(member.TenantId, member.UserId, member.MembershipId, AppPermissions.Assistant.Use) == true;

    private async Task<WorkspaceAssistantGrant?> GrantAsync(WorkspaceAuthority member, CancellationToken ct)
    {
        if (!options.Value.Enabled || await db.Set<AssistantSetting>().AsNoTracking()
            .SingleOrDefaultAsync(s => s.Id == AssistantSetting.SingletonId && s.IsEnabled, ct) is not { } deployment)
        {
            return null;
        }
        var policy = await db.ReadAssistantWorkspacePolicyAsync(member.TenantId, ct);
        return !policy.IsEnabled ? null
            : new WorkspaceAssistantGrant(member, deployment, policy, options.Value, history.Value);
    }
}
