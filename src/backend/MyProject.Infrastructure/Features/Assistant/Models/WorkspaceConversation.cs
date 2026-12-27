namespace MyProject.Infrastructure.Features.Assistant.Models;

/// <summary>
/// Private assistant conversation of one workspace membership. Owned by the membership, not the account, so leaving
/// a workspace removes the history and rejoining starts empty. Only lifecycle and ownership metadata are cleartext;
/// <see cref="EncryptedMetadata"/>, <see cref="TurnCount"/> and <see cref="Revision"/> keep the meaning they have on
/// <see cref="AssistantConversation"/>.
/// </summary>
internal sealed class WorkspaceConversation
{
    /// <summary>Workspace that owns this conversation.</summary>
    public required Guid TenantId { get; init; }

    /// <summary>Stable identifier within <see cref="TenantId"/>.</summary>
    public required Guid Id { get; init; }

    /// <summary>The only membership that can read or change this conversation. The account is derived from it.</summary>
    public required Guid MembershipId { get; init; }

    /// <summary>Per-membership slot, unique so two concurrent creates cannot exceed the conversation limit.</summary>
    public int Slot { get; init; }

    /// <summary>Sealed title, target and content version, in the legacy history metadata format.</summary>
    public required string EncryptedMetadata { get; set; }

    /// <summary>UTC time of the last change.</summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>Completed exchanges, equal to the highest <see cref="WorkspaceExchange.Sequence"/>.</summary>
    public int TurnCount { get; set; }

    /// <summary>Rotated on every change. Optimistic concurrency token.</summary>
    public Guid Revision { get; set; }
}

/// <summary>One encrypted completed exchange of a <see cref="WorkspaceConversation"/>, numbered from 1.</summary>
internal sealed class WorkspaceExchange
{
    /// <summary>Workspace of the conversation.</summary>
    public required Guid TenantId { get; init; }

    /// <summary>Membership of the conversation, repeated so row security reads only this row.</summary>
    public required Guid MembershipId { get; init; }

    /// <summary>Conversation within <see cref="TenantId"/>.</summary>
    public required Guid ConversationId { get; init; }

    /// <summary>Position in the conversation, starting at 1.</summary>
    public int Sequence { get; init; }

    /// <summary>Sealed question and answer.</summary>
    public required string EncryptedTurn { get; set; }
}
