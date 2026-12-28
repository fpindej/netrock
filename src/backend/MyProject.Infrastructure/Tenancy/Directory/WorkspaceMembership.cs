namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>
/// A membership has its own identity so rejoining cannot inherit grants or private history
/// from a previous membership. Suspension preserves that identity.
/// </summary>
internal sealed class WorkspaceMembership
{
    /// <summary>Workspace that owns this record.</summary>
    public required Guid TenantId { get; init; }

    /// <summary>Identifier of this membership.</summary>
    public required Guid Id { get; init; }

    /// <summary>Global account linked to the membership.</summary>
    public required Guid UserId { get; init; }

    /// <summary>Whether the member holds ownership responsibilities.</summary>
    public bool IsOwner { get; set; }

    /// <summary>
    /// Latest administrative lock receipt acknowledged on accepting ownership. Null for an
    /// owner who had never been locked. A later incident invalidates this approval.
    /// </summary>
    public Guid? OwnerApprovedAfterLockId { get; set; }

    /// <summary>Whether workspace access is suspended without removing membership.</summary>
    public bool IsSuspended { get; set; }

    /// <summary>True only for a current suspension imposed under delegated authority.</summary>
    public bool SuspendedByDelegate { get; set; }
}
