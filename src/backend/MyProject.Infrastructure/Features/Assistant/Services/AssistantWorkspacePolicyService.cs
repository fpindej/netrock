using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Assistant.Extensions;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>
/// Owner administration of the workspace assistant policy. Every operation starts from the request's admitted owner and
/// validated session, then revalidates that exact membership inside a workspace-bound transaction: reads in one
/// read-only snapshot, writes through <see cref="WorkspaceWriteTransaction"/> under the workspace lock, which also
/// serializes every policy change. A change replaces the revision and commits its workspace receipt with it.
/// </summary>
internal sealed partial class AssistantWorkspacePolicyService(
    MyProjectDbContext db,
    TimeProvider timeProvider,
    WorkspaceAdmission admission,
    IHttpContextAccessor http,
    IOptions<AssistantOptions> options,
    AssistantWorkspaceKeyCodec codec) : IAssistantWorkspacePolicyService, IAssistantWorkspaceKeyService
{
    /// <summary>The workspace receipt of a committed policy change.</summary>
    internal const string ChangedAction = "assistant_policy.changed";

    /// <inheritdoc />
    public async Task<AssistantWorkspacePolicyRead> GetAsync(Guid tenantId, Guid expectedMembershipId,
        CancellationToken cancellationToken = default)
    {
        var admitted = Admit(tenantId, expectedMembershipId, out var session, out _);
        if (admitted != AssistantWorkspacePolicyOutcome.Success || session is null)
        {
            return Failed(admitted);
        }

        return await db.ReadWorkspaceSnapshotAsync(tenantId, session, timeProvider, async (authority, ct) =>
        {
            var decision = Decide(authority, tenantId, session.UserId, expectedMembershipId);
            if (decision != AssistantWorkspacePolicyOutcome.Success)
            {
                return Failed(decision);
            }

            var policy = await db.ReadAssistantWorkspacePolicyAsync(tenantId, ct);
            var ceilings = await CeilingsAsync(authority!.Multiple, ct);
            return new AssistantWorkspacePolicyRead(AssistantWorkspacePolicyOutcome.Success, policy.Revision,
                policy.ToValues(), ceilings.Workspace, ceilings.Member);
        }, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<AssistantWorkspacePolicyRead> UpdateAsync(Guid tenantId, Guid expectedMembershipId,
        Guid expectedRevision, AssistantWorkspacePolicyValues values, CancellationToken cancellationToken = default)
    {
        var admitted = Admit(tenantId, expectedMembershipId, out var session, out var member);
        if (admitted != AssistantWorkspacePolicyOutcome.Success || session is null || member is null)
        {
            return Failed(admitted);
        }

        if (values is not { IsValid: true })
        {
            return Failed(AssistantWorkspacePolicyOutcome.Invalid);
        }

        var workspaceLimit = AssistantWorkspacePolicyExtensions.ToStored(values.WorkspaceLimit);
        var memberLimit = AssistantWorkspacePolicyExtensions.ToStored(values.MemberLimit);
        // Generated once, so a retried attempt writes the same revision and receipt.
        var revision = Guid.NewGuid();
        var eventId = Guid.NewGuid();

        // Each attempt sets both as its last action before returning, so a retry never inherits them.
        (int Workspace, int Member) ceilings = default;
        var stale = false;
        var current = Guid.Empty;
        var outcome = await db.ExecuteWorkspaceWriteAsync(tenantId, member.MembershipId, session, timeProvider,
            authority => authority.IsOwner, async ct =>
            {
                ceilings = await CeilingsAsync(member.Multiple, ct);
                var stored = await db.ReadAssistantWorkspacePolicyAsync(tenantId, ct);

                // A repeated request after a lost response finds its own result and records nothing new.
                if (stored.ToValues() == values)
                {
                    (stale, current) = (false, stored.Revision);
                    return true;
                }

                if (stored.Revision != expectedRevision)
                {
                    (stale, current) = (true, stored.Revision);
                    return false;
                }

                var changed = stored.Revision == Guid.Empty
                    ? await db.Database.ExecuteSqlAsync($"""
                        INSERT INTO auth."AssistantWorkspacePolicies"
                            ("TenantId", "Revision", "Enabled", "PersonalKeysEnabled", "HistoryEnabled", "WorkspaceLimit", "MemberLimit")
                        VALUES ({tenantId}, {revision}, {values.IsEnabled}, {values.PersonalKeysEnabled},
                            {values.HistoryEnabled}, {workspaceLimit}, {memberLimit})
                        """, ct)
                    : await db.Set<AssistantWorkspacePolicy>()
                        .Where(p => p.TenantId == tenantId && p.Revision == expectedRevision)
                        .ExecuteUpdateAsync(s => s
                            .SetProperty(p => p.Revision, revision)
                            .SetProperty(p => p.IsEnabled, values.IsEnabled)
                            .SetProperty(p => p.PersonalKeysEnabled, values.PersonalKeysEnabled)
                            .SetProperty(p => p.HistoryEnabled, values.HistoryEnabled)
                            .SetProperty(p => p.WorkspaceLimit, workspaceLimit)
                            .SetProperty(p => p.MemberLimit, memberLimit), ct);
                if (changed != 1)
                {
                    throw new InvalidOperationException("The workspace assistant policy was not stored.");
                }

                await db.AppendWorkspaceAuditAsync(tenantId, eventId, member.MembershipId, ChangedAction,
                    timeProvider.GetUtcNow().UtcDateTime, ct);
                (stale, current) = (false, revision);
                return true;
            }, cancellationToken);

        return outcome switch
        {
            WorkspaceWriteOutcome.Success => new AssistantWorkspacePolicyRead(AssistantWorkspacePolicyOutcome.Success,
                current, values, ceilings.Workspace, ceilings.Member),
            WorkspaceWriteOutcome.Missing => Failed(stale ? AssistantWorkspacePolicyOutcome.Stale : AssistantWorkspacePolicyOutcome.Missing),
            WorkspaceWriteOutcome.Forbidden => Failed(AssistantWorkspacePolicyOutcome.Forbidden),
            WorkspaceWriteOutcome.Busy => Failed(AssistantWorkspacePolicyOutcome.Busy),
            _ => throw new InvalidOperationException("Unknown workspace write outcome.")
        };
    }

    private async Task<(int Workspace, int Member)> CeilingsAsync(bool multiple, CancellationToken ct)
    {
        // Select only the two budgets. A missing settings row means the deployment is off.
        var limits = await db.Set<AssistantSetting>().Where(s => s.Id == AssistantSetting.SingletonId)
            .Select(s => new { s.DeploymentLimit, s.UserLimit }).SingleOrDefaultAsync(ct);
        var workspace = options.Value.WorkspaceCeiling(limits?.DeploymentLimit ?? 0, multiple);
        return (workspace, Math.Min(workspace, limits?.UserLimit ?? 0));
    }

    /// <summary>The request-entry check shared by every operation. Revalidated later inside the transaction.</summary>
    private AssistantWorkspacePolicyOutcome Admit(Guid tenantId, Guid expectedMembershipId,
        out ValidatedSession? session, out WorkspaceAuthority? member)
    {
        session = http.HttpContext?.Features.Get<ValidatedSession>();
        member = admission.Authority;
        return session is null
            ? AssistantWorkspacePolicyOutcome.Missing
            : Decide(member, tenantId, session.UserId, expectedMembershipId);
    }

    private static AssistantWorkspacePolicyOutcome Decide(WorkspaceAuthority? authority, Guid tenantId, Guid userId,
        Guid expectedMembershipId)
    {
        if (authority is null || authority.TenantId != tenantId || authority.UserId != userId)
        {
            return AssistantWorkspacePolicyOutcome.Missing;
        }

        return authority.IsOwner && authority.MembershipId == expectedMembershipId
            ? AssistantWorkspacePolicyOutcome.Success
            : AssistantWorkspacePolicyOutcome.Forbidden;
    }

    private static AssistantWorkspacePolicyRead Failed(AssistantWorkspacePolicyOutcome outcome) =>
        new(outcome, Guid.Empty, null, 0, 0);
}
