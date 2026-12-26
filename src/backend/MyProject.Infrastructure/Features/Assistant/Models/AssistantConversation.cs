namespace MyProject.Infrastructure.Features.Assistant.Models;

/// <summary>Single-tenant private conversation. Only lifecycle and ownership metadata are cleartext.</summary>
internal sealed class AssistantConversation
{
    public Guid Id { get; init; }
    public Guid UserId { get; init; }
    public int Slot { get; init; }
    public required string EncryptedMetadata { get; set; }
    public DateTime UpdatedAt { get; set; }
    public int TurnCount { get; set; }
    public Guid Revision { get; set; }
}

/// <summary>One encrypted completed exchange, addressed by conversation and sequence number.</summary>
internal sealed class AssistantExchange
{
    public Guid ConversationId { get; init; }
    public int Sequence { get; init; }
    public required string EncryptedTurn { get; set; }
}
