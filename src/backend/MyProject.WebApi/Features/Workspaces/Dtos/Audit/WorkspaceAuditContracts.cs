using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using JetBrains.Annotations;
using MyProject.Application.Tenancy.Audit;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Workspaces.Dtos.Audit;

/// <summary>One page of the workspace audit log, optionally narrowed to one membership.</summary>
public sealed class ListWorkspaceAuditRequest : PaginatedRequest
{
    /// <summary>The owner membership the caller acts through, as returned by the workspace authority.</summary>
    [Required]
    [Description("The owner membership the caller acts through, as returned by the workspace authority.")]
    public Guid? ExpectedMembershipId { get; [UsedImplicitly] set; }

    /// <summary>Only receipts performed by this membership or recorded against it. It may since have been removed.</summary>
    [Description("Only receipts performed by this membership or recorded against it. It may since have been removed.")]
    public Guid? MembershipId { get; [UsedImplicitly] set; }
}

/// <summary>Page bound to the workspace and the viewing owner's current membership.</summary>
/// <param name="TenantId">The routed workspace.</param>
/// <param name="MembershipId">The viewing owner's membership.</param>
/// <param name="TotalCount">Matching receipts.</param>
/// <param name="PageNumber">The page that was requested.</param>
/// <param name="PageSize">The page size that was requested.</param>
/// <param name="Items">Newest first; receipts at the same instant in a fixed order.</param>
public sealed record WorkspaceAuditResponse(Guid TenantId, Guid MembershipId, int TotalCount, int PageNumber,
    int PageSize, IReadOnlyList<WorkspaceAuditEventResponse> Items);

/// <summary>One immutable workspace receipt. Carries workspace-local identifiers only, never account details.</summary>
/// <param name="Action">Dotted lowercase action code, such as workspace_member.suspended.</param>
/// <param name="OccurredAt">When the action happened, in UTC.</param>
/// <param name="ActorMembershipId">Membership that performed the action. It may since have been removed.</param>
/// <param name="TargetType">The kind of subject, or null when the receipt records none.</param>
/// <param name="TargetId">The subject's workspace-local identifier, present exactly when targetType is.</param>
public sealed record WorkspaceAuditEventResponse(string Action, DateTime OccurredAt, Guid ActorMembershipId,
    WorkspaceAuditTarget? TargetType, Guid? TargetId);
