using MyProject.Application.Tenancy;

namespace MyProject.Infrastructure.Tenancy.Support;

/// <summary>
/// A platform-owned record of one operator's diagnostic access to one workspace, never a membership. The row is the
/// live state; the platform audit event that shares its identifier is the permanent record. Ending a grant keeps the
/// row with its end, so the partial unique index allows one open grant per operator.
/// </summary>
internal sealed class WorkspaceSupportGrant
{
    /// <summary>Stable grant identity, also the identifier of its start audit event.</summary>
    public required Guid Id { get; init; }

    /// <summary>The operator account holding the grant.</summary>
    public required Guid OperatorUserId { get; init; }

    /// <summary>The session that started the grant. Diagnostics are served to this session only.</summary>
    public required Guid SessionId { get; init; }

    /// <summary>The workspace the grant reads.</summary>
    public required Guid TenantId { get; init; }

    /// <summary>The fixed reason chosen at start.</summary>
    public required SupportGrantReason Reason { get; init; }

    /// <summary>Start in UTC, read from the database clock of the starting transaction.</summary>
    public required DateTime StartedAt { get; init; }

    /// <summary>Exclusive deadline in UTC, exactly the fixed lifetime after the start.</summary>
    public required DateTime ExpiresAt { get; init; }

    /// <summary>
    /// When the grant ended, from the database clock of the ending transaction, or <c>null</c> while it is open.
    /// Before the deadline for an exit or revocation, at or after it for an expiry.
    /// </summary>
    public DateTime? EndedAt { get; init; }

    /// <summary>How the grant ended, or <c>null</c> while it is open.</summary>
    public SupportGrantEndReason? EndReason { get; init; }

    /// <summary>The account that ended it, or <c>null</c> while it is open or when the system closed it on expiry.</summary>
    public Guid? EndedByUserId { get; init; }
}
