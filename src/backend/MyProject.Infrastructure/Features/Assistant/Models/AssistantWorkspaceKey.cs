namespace MyProject.Infrastructure.Features.Assistant.Models;

/// <summary>One workspace-owned connection. Revocation clears the ciphertext and advances the revision.</summary>
internal sealed class AssistantWorkspaceKey
{
    /// <summary>Workspace that pays for this connection, independent of its current owners.</summary>
    public required Guid TenantId { get; init; }
    /// <summary>Exact server catalog identifier.</summary>
    public required string Provider { get; init; }
    /// <summary>Compare-and-swap token retained even when revoked, preventing stale adds.</summary>
    public required Guid Revision { get; init; }
    /// <summary>Authenticated credential or null after revocation.</summary>
    public string? EncryptedKey { get; init; }
}
