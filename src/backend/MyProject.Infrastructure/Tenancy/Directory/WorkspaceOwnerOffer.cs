namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>
/// A single pending nomination, never a membership. Replacing, cancelling or accepting an offer
/// removes it. Audit entries retain the decision after removal or account deletion: a platform nomination shares its
/// identifier with a global audit event, an owner transfer with a workspace receipt.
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

    /// <summary>
    /// The owner membership that offered a <see cref="OwnerOfferKind.Transfer"/> and is demoted on acceptance. Null for
    /// platform nominations. Removing that membership removes the offer.
    /// </summary>
    public Guid? NominatingMembershipId { get; init; }

    /// <summary>
    /// The exact membership of <see cref="UserId"/> promoted by a <see cref="OwnerOfferKind.Transfer"/>. Null for
    /// platform nominations. Removing that membership removes the offer, and a later membership never matches it.
    /// </summary>
    public Guid? RecipientMembershipId { get; init; }

    /// <summary>
    /// The nominating owner's latest ownership revocation at the offer, or <c>null</c> for a never-locked account or a
    /// platform nomination. Any later incident invalidates the transfer, even after a later re-approval.
    /// </summary>
    public Guid? NominatorRevocationId { get; init; }
}

/// <summary>
/// Only initial activation and loss of all recoverable owners permit a platform nomination. A transfer is the decision
/// of one recoverable owner in an active workspace and never involves the platform.
/// </summary>
internal enum OwnerOfferKind
{
    /// <summary>The workspace is still pending activation.</summary>
    FirstOwner,

    /// <summary>No owner is recoverable. An independent workspace suspension must remain in force.</summary>
    Recovery,

    /// <summary>
    /// An owner hands their ownership to another member of the same active workspace. Other owners are unaffected.
    /// </summary>
    Transfer
}
