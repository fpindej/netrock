namespace MyProject.Infrastructure.Tenancy.Invitations;

/// <summary>
/// A pending, single-use invitation into one workspace, never a membership. It is addressed to the exact normalized
/// email an owner entered and, when that email belonged to exactly one verified account at issuance, bound to that
/// account. An unbound invitation looks the same to owners and can never be redeemed, so issuance discloses nothing
/// about which accounts exist. Revoking or accepting an invitation removes it; workspace receipts keep the decision.
/// </summary>
internal sealed class WorkspaceInvitation
{
    /// <summary>The workspace the invitation admits into.</summary>
    public required Guid TenantId { get; init; }

    /// <summary>Stable invitation identity, the target of its workspace receipts.</summary>
    public required Guid Id { get; init; }

    /// <summary>The exact email the owner entered, normalized like account emails. Unique per workspace.</summary>
    public required string NormalizedEmail { get; init; }

    /// <summary>
    /// The verified account that owned <see cref="NormalizedEmail"/> at issuance, or null when none did, that account
    /// was deleted since, or its membership of the workspace was removed since. Never shown to owners.
    /// </summary>
    public Guid? RecipientUserId { get; init; }

    /// <summary>The recipient's latest ownership revocation at issuance. Any later administrative lock invalidates the invitation.</summary>
    public Guid? ExpectedRevocationId { get; init; }

    /// <summary>The owner membership that issued the invitation. Its authority is rechecked at redemption.</summary>
    public required Guid InviterMembershipId { get; init; }

    /// <summary>Workspace name disclosed to the recipient, recorded at issuance.</summary>
    public required string WorkspaceName { get; init; }

    /// <summary>The workspace-local role granted on acceptance, or null for a roleless membership.</summary>
    public Guid? RoleId { get; init; }

    /// <summary>Role name at issuance, disclosed to the recipient. Null without a role.</summary>
    public string? RoleName { get; init; }

    /// <summary>Role rank at issuance. Null without a role.</summary>
    public int? RoleRank { get; init; }

    /// <summary>Effective workspace grants of the role at issuance, in ordinal order. Null without a role.</summary>
    public string[]? RolePermissions { get; init; }

    /// <summary>When the invitation was issued, in UTC.</summary>
    public required DateTime CreatedAt { get; init; }

    /// <summary>Exclusive deadline in UTC.</summary>
    public required DateTime ExpiresAt { get; init; }
}
