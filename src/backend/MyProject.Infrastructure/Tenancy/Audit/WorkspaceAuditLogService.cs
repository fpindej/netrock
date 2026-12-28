using System.Collections.Frozen;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Tenancy.Audit;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Infrastructure.Tenancy.Invitations;

namespace MyProject.Infrastructure.Tenancy.Audit;

/// <summary>
/// Owner reads of <see cref="WorkspaceAuditEvent"/> receipts. Starts from the request's admitted owner and its
/// validated session, then revalidates that exact membership and reads the page in one read-only snapshot bound to the
/// routed workspace, where row security also limits receipts to that workspace. Returns only the action code, time,
/// acting membership and a typed workspace-local subject, never the receipt identifier: an ownership acceptance reuses
/// its platform nomination's audit identifier.
/// </summary>
internal sealed class WorkspaceAuditLogService(
    MyProjectDbContext db,
    TimeProvider timeProvider,
    WorkspaceAdmission admission,
    IHttpContextAccessor http) : IWorkspaceAuditLog
{
    /// <summary>
    /// What <see cref="WorkspaceAuditEvent.TargetId"/> identifies for each action that records one, taken from every
    /// writer. An action missing here is returned without a subject and never matches the membership filter by subject.
    /// </summary>
    private static readonly FrozenDictionary<string, WorkspaceAuditTarget> Targets = new Dictionary<string, WorkspaceAuditTarget>
    {
        ["workspace_member.roles_changed"] = WorkspaceAuditTarget.Membership,
        ["workspace_member.suspended"] = WorkspaceAuditTarget.Membership,
        ["workspace_member.resumed"] = WorkspaceAuditTarget.Membership,
        ["workspace_member.removed"] = WorkspaceAuditTarget.Membership,
        [InitialWorkspaceMembership.EnrolledAction] = WorkspaceAuditTarget.Membership,
        [WorkspaceOwnershipTransferService.OfferedAction] = WorkspaceAuditTarget.Membership,
        [WorkspaceOwnerTransferAcceptance.DemotedAction] = WorkspaceAuditTarget.Membership,
        // Written by the platform owner acceptance for each owner membership it replaces.
        ["workspace.owner_replaced"] = WorkspaceAuditTarget.Membership,
        ["workspace_role.created"] = WorkspaceAuditTarget.Role,
        ["workspace_role.repositioned"] = WorkspaceAuditTarget.Role,
        ["workspace_role.renamed"] = WorkspaceAuditTarget.Role,
        ["workspace_role.permissions_changed"] = WorkspaceAuditTarget.Role,
        ["workspace_role.deleted"] = WorkspaceAuditTarget.Role,
        [WorkspaceInvitationService.IssuedAction] = WorkspaceAuditTarget.Invitation,
        [WorkspaceInvitationService.RevokedAction] = WorkspaceAuditTarget.Invitation,
        [WorkspaceInvitationService.ExpiredAction] = WorkspaceAuditTarget.Invitation,
        [WorkspaceInvitationService.InvalidatedAction] = WorkspaceAuditTarget.Invitation,
        [WorkspaceInvitationService.AcceptedAction] = WorkspaceAuditTarget.Invitation,
        [WorkspaceOwnershipTransferService.WithdrawnAction] = WorkspaceAuditTarget.OwnershipTransfer,
        [WorkspaceOwnerTransferAcceptance.AcceptedAction] = WorkspaceAuditTarget.OwnershipTransfer
    }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Actions whose subject is a membership, for the membership filter.</summary>
    private static readonly string[] MembershipActions =
        Targets.Where(t => t.Value == WorkspaceAuditTarget.Membership).Select(t => t.Key).Order(StringComparer.Ordinal).ToArray();

    /// <inheritdoc />
    public async Task<WorkspaceAuditPage> ListAsync(Guid tenantId, Guid expectedMembershipId, Guid? membershipId,
        int pageNumber, int pageSize, CancellationToken cancellationToken = default)
    {
        var session = http.HttpContext?.Features.Get<ValidatedSession>();
        var admitted = session is null
            ? WorkspaceAuditOutcome.Missing
            : Decide(admission.Authority, tenantId, session.UserId, expectedMembershipId);
        if (admitted == WorkspaceAuditOutcome.Success
            && (pageNumber < 1 || pageSize is < 1 or > WorkspaceAuditLimits.MaxPageSize
                || (long)(pageNumber - 1) * pageSize > int.MaxValue || membershipId == Guid.Empty))
        {
            admitted = WorkspaceAuditOutcome.Invalid;
        }

        if (admitted != WorkspaceAuditOutcome.Success || session is null)
        {
            return new WorkspaceAuditPage(admitted, [], 0, pageNumber, pageSize);
        }

        return await db.ReadWorkspaceSnapshotAsync(tenantId, session, timeProvider, async (authority, ct) =>
        {
            var decision = Decide(authority, tenantId, session.UserId, expectedMembershipId);
            if (decision != WorkspaceAuditOutcome.Success)
            {
                return new WorkspaceAuditPage(decision, [], 0, pageNumber, pageSize);
            }

            var events = db.Set<WorkspaceAuditEvent>().AsNoTracking().Where(e => e.TenantId == tenantId);
            if (membershipId is { } subject)
            {
                events = events.Where(e => e.ActorMembershipId == subject
                    || (e.TargetId == subject && MembershipActions.Contains(e.Action)));
            }

            var total = await events.CountAsync(ct);
            var rows = await events
                .OrderByDescending(e => e.OccurredAt)
                .ThenByDescending(e => e.Id)
                .Skip((pageNumber - 1) * pageSize)
                .Take(pageSize)
                .Select(e => new { e.Action, e.OccurredAt, e.ActorMembershipId, e.TargetId })
                .ToListAsync(ct);

            var items = rows.Select(r =>
            {
                WorkspaceAuditTarget? type = r.TargetId is not null && Targets.TryGetValue(r.Action, out var known) ? known : null;
                return new WorkspaceAuditEntry(r.Action, DateTime.SpecifyKind(r.OccurredAt, DateTimeKind.Utc),
                    r.ActorMembershipId, type, type is null ? null : r.TargetId);
            }).ToList();
            return new WorkspaceAuditPage(WorkspaceAuditOutcome.Success, items, total, pageNumber, pageSize);
        }, cancellationToken);
    }

    /// <summary>Only an approved owner, through the membership the caller expects, of the routed workspace.</summary>
    private static WorkspaceAuditOutcome Decide(WorkspaceAuthority? authority, Guid tenantId, Guid userId,
        Guid expectedMembershipId)
    {
        if (authority is null || authority.TenantId != tenantId || authority.UserId != userId)
        {
            return WorkspaceAuditOutcome.Missing;
        }

        return authority.IsOwner && authority.MembershipId == expectedMembershipId
            ? WorkspaceAuditOutcome.Success
            : WorkspaceAuditOutcome.Forbidden;
    }
}
