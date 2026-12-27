namespace MyProject.Application.Tenancy.Audit;

/// <summary>
/// Owner read access to the immutable receipts of the workspace selected by the request. Receipts carry workspace-local
/// identifiers and action codes only: never the global audit log, account identifiers, names or contact details.
/// </summary>
public interface IWorkspaceAuditLog
{
    /// <summary>
    /// Lists one page of the workspace's receipts, newest first, after revalidating the admitted owner in the same
    /// snapshot.
    /// </summary>
    /// <param name="tenantId">Workspace selected by the route.</param>
    /// <param name="expectedMembershipId">Membership the caller believes it acts through. Never a source of authority.</param>
    /// <param name="membershipId">
    /// When set, only receipts performed by this membership or recorded against it as their subject. It need not
    /// still exist: receipts outlive the membership.
    /// </param>
    /// <param name="pageNumber">One-based page number.</param>
    /// <param name="pageSize">Receipts per page, from 1 to <see cref="WorkspaceAuditLimits.MaxPageSize"/>.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The page on <see cref="WorkspaceAuditOutcome.Success"/>, otherwise an empty page.</returns>
    Task<WorkspaceAuditPage> ListAsync(Guid tenantId, Guid expectedMembershipId, Guid? membershipId, int pageNumber,
        int pageSize, CancellationToken cancellationToken = default);
}

/// <summary>Bounds that the workspace audit read enforces.</summary>
public static class WorkspaceAuditLimits
{
    /// <summary>Largest page the audit read returns.</summary>
    public const int MaxPageSize = 100;
}

/// <summary>What the workspace audit read reports.</summary>
public enum WorkspaceAuditOutcome
{
    /// <summary>The page was read.</summary>
    Success,

    /// <summary>The session or the caller's workspace authority is gone.</summary>
    Missing,

    /// <summary>The caller is an active member, but not an approved owner or not through the expected membership.</summary>
    Forbidden,

    /// <summary>The paging is out of range or the membership filter is empty.</summary>
    Invalid
}

/// <summary>The kind of workspace-local subject a receipt records.</summary>
public enum WorkspaceAuditTarget
{
    /// <summary>A membership of the workspace, which may since have been removed.</summary>
    Membership,

    /// <summary>A role of the workspace, which may since have been deleted.</summary>
    Role,

    /// <summary>An invitation of the workspace, which may since have been accepted, revoked or expired.</summary>
    Invitation,

    /// <summary>An ownership transfer offer of the workspace.</summary>
    OwnershipTransfer
}

/// <summary>One immutable workspace receipt.</summary>
/// <param name="Action">Dotted lowercase action code, such as <c>workspace_member.suspended</c>.</param>
/// <param name="OccurredAt">When the action happened, in UTC.</param>
/// <param name="ActorMembershipId">Membership that performed the action. It may since have been removed.</param>
/// <param name="TargetType">The kind of subject, or null when the receipt records none or its kind is unknown.</param>
/// <param name="TargetId">The subject's workspace-local identifier, present exactly when <paramref name="TargetType"/> is.</param>
public sealed record WorkspaceAuditEntry(string Action, DateTime OccurredAt, Guid ActorMembershipId,
    WorkspaceAuditTarget? TargetType, Guid? TargetId);

/// <summary>Result of listing workspace receipts.</summary>
/// <param name="Outcome">Why the page may be empty.</param>
/// <param name="Items">Newest first; receipts at the same instant in a fixed order.</param>
/// <param name="TotalCount">Matching receipts, read in the same snapshot as the page. Zero unless the read succeeded.</param>
/// <param name="PageNumber">The page that was requested.</param>
/// <param name="PageSize">The page size that was requested.</param>
public sealed record WorkspaceAuditPage(WorkspaceAuditOutcome Outcome, IReadOnlyList<WorkspaceAuditEntry> Items,
    int TotalCount, int PageNumber, int PageSize);
