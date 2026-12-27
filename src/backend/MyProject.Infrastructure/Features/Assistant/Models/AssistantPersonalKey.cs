namespace MyProject.Infrastructure.Features.Assistant.Models;

/// <summary>One encrypted credential per account and approved provider. Workspace access never transfers ownership.</summary>
internal sealed class AssistantPersonalKey
{
    public required Guid UserId { get; init; }
    public required string Provider { get; init; }
    public required Guid Revision { get; set; }
    public required string EncryptedKey { get; set; }
}
