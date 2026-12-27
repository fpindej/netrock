namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>
/// A single pending nomination, never a membership. Replacing, cancelling or accepting an offer
/// removes it. Audit entries retain the decision after removal or account deletion.
/// </summary>
internal sealed class WorkspaceOwnerOffer
{
    /// <summary>The workspace affected by acceptance.</summary>
    public required Guid TenantId { get; init; }

    /// <summary>Stable offer identity, also the immutable nomination audit ID.</summary>
    public required Guid Id { get; init; }

    /// <summary>The verified account that must accept.</summary>
    public required Guid UserId { get; init; }

    /// <summary>Last revocation observed at nomination. Any later lock invalidates this decision.</summary>
    public required Guid? ExpectedRevocationId { get; init; }

    /// <summary>Name disclosed to the nominee without opening the workspace to that account.</summary>
    public required string WorkspaceName { get; init; }

    /// <summary>State the workspace must still be in at acceptance.</summary>
    public required OwnerOfferKind Kind { get; init; }

    /// <summary>Exclusive deadline in UTC.</summary>
    public required DateTime ExpiresAt { get; init; }
}

/// <summary>Only initial activation and loss of all recoverable owners permit a platform nomination.</summary>
internal enum OwnerOfferKind
{
    /// <summary>The workspace is still pending activation.</summary>
    FirstOwner,

    /// <summary>No owner is recoverable. An independent workspace suspension must remain in force.</summary>
    Recovery
}
