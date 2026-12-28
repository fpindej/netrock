using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MyProject.Application.Features.Assistant.Dtos;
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
    /// <summary>The exact account and membership resolved in this transaction.</summary>
    internal WorkspaceAuthority Authority => authority;

    /// <summary>Workspace resolved by the current authorization check.</summary>
    internal Guid TenantId => authority.TenantId;
    /// <summary>Membership pinned for the request.</summary>
    internal Guid MembershipId => authority.MembershipId;
    /// <summary>Account responsible for personal credentials and counters.</summary>
    internal Guid UserId => authority.UserId;
    /// <summary>Current shared connections and switches.</summary>
    internal AssistantSetting Deployment => deployment;
    /// <summary>The selected provider's credential, independent of the runtime switch and other providers.</summary>
    internal Guid PlatformKeyRevision(string provider, AssistantDestination destination) =>
        AssistantSettingsService.PlatformKeyRevision(deployment, options, provider, destination);

    /// <summary>Revision invalidating an in-flight reservation.</summary>
    internal Guid PolicyRevision => policy.Revision;
    /// <summary>A workspace owner may lower the operator ceiling but cannot raise it.</summary>
    internal int WorkspaceLimit => Math.Min(policy.WorkspaceLimit,
        options.WorkspaceCeiling(deployment.DeploymentLimit, authority.Multiple));

    /// <summary>Per-account daily ceiling here.</summary>
    internal int MemberLimit => Math.Min(policy.MemberLimit, deployment.UserLimit);
    /// <summary>Personal billing requires all deployment, workspace and member approvals.</summary>
    internal bool PersonalKeys => policy.PersonalKeysEnabled && options.PersonalKeysOn(deployment.PersonalKeysEnabled)
        && Allows(AppPermissions.Assistant.PersonalKeys);
    /// <summary>Workspace billing requires a server opt-in and an explicit local grant.</summary>
    internal bool WorkspaceKeys => options.AllowWorkspaceKeys && Allows(AppPermissions.Assistant.WorkspaceKeys);
    /// <summary>Saving is opt-in and requires both policy and member approval.</summary>
    internal bool History => policy.HistoryEnabled && history.Enabled && Allows(AppPermissions.Assistant.History);

    /// <summary>Only the operator can opt into paying for tiered models across workspaces.</summary>
    internal bool AllowsShared(AssistantDestination destination, string model) =>
        !authority.Multiple || options.AllowSharedTieredModels || !destination.RequiredGrants(model).Any();

    /// <summary>Test an exact local permission.</summary>
    internal bool Allows(string permission) => authority.HasPermission(TenantId, UserId, MembershipId, permission);

    /// <summary>Recheck the payer under the live grant before delivery and history persistence.</summary>
    internal async Task<bool> FundingIsCurrentAsync(MyProjectDbContext dbContext, string name, string model,
        AssistantDestination destination, AssistantFunding funding, CancellationToken ct) =>
        funding.Source switch
        {
            AssistantFundingSource.Platform => AllowsShared(destination, model)
                && (funding.Revision is null || PlatformKeyRevision(name, destination) == funding.Revision),
            AssistantFundingSource.Workspace => WorkspaceKeys && AllowsShared(destination, model)
                && await dbContext.Set<AssistantWorkspaceKey>().AnyAsync(k => k.TenantId == TenantId
                    && k.Provider == name && k.Revision == funding.Revision && k.EncryptedKey != null, ct),
            AssistantFundingSource.Personal => PersonalKeys
                && await dbContext.Set<AssistantPersonalKey>().AnyAsync(k => k.UserId == UserId
                    && k.Provider == name && k.Revision == funding.Revision, ct),
            _ => false
        };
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

    /// <summary>Initial admission only. Every operation must also check live grants.</summary>
    internal bool IsAdmitted => Current is not null;

    /// <summary>Run under a fresh account, membership and policy snapshot.</summary>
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

    /// <summary>Authorize and commit a short member write under shared governance locks.</summary>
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
