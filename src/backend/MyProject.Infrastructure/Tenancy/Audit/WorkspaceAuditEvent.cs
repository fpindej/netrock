namespace MyProject.Infrastructure.Tenancy.Audit;

/// <summary>
/// An immutable receipt of one write inside a workspace. It stores identifiers and an action code only, never
/// names, account identifiers or other personal data. Rows are appended through
/// <see cref="WorkspaceAuditExtensions"/> and cannot be changed or deleted by the runtime login.
/// </summary>
internal sealed class WorkspaceAuditEvent
{
    /// <summary>Workspace that owns this receipt.</summary>
    public required Guid TenantId { get; init; }

    /// <summary>Identifier of this receipt, chosen by the writer so a retry can recognize a committed write.</summary>
    public required Guid Id { get; init; }

    /// <summary>
    /// Membership that performed the action. Not a foreign key: the receipt outlives the membership, and a
    /// membership identity is never reused.
    /// </summary>
    public required Guid ActorMembershipId { get; init; }

    /// <summary>Dotted lowercase action code, such as <c>workspace.renamed</c>.</summary>
    public required string Action { get; init; }

    /// <summary>When the action happened, in UTC.</summary>
    public required DateTime OccurredAt { get; init; }
}
