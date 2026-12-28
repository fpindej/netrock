using MyProject.Shared;

namespace MyProject.Application.Features.Assistant;

/// <summary>Credential management by a current owner of the selected workspace.</summary>
public interface IAssistantWorkspaceKeyService
{
    /// <summary>Return approved providers and any saved connections that still need removal.</summary>
    Task<Result<AssistantWorkspaceKeysOutput>> ListAsync(Guid tenantId, Guid membershipId, CancellationToken ct);

    /// <summary>Save a validated secret, or revoke the exact observed credential when the key is null.</summary>
    Task<Result> ChangeAsync(Guid tenantId, Guid membershipId, string provider, Guid expectedRevision, string? apiKey,
        CancellationToken ct);
}

/// <summary>Owner-visible, nonsecret status. Management is independent of permission to send requests.</summary>
public sealed record AssistantWorkspaceKeysOutput(Guid MembershipId, IReadOnlyList<AssistantWorkspaceKeyOutput> Providers);

/// <summary>Revision is empty only before the first save. Removed destinations remain revocable.</summary>
public sealed record AssistantWorkspaceKeyOutput(string Provider, Guid Revision, bool HasKey, bool CanSave, bool Usable);
