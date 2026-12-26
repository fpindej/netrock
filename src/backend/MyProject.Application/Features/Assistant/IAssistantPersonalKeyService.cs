using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Shared;

namespace MyProject.Application.Features.Assistant;

/// <summary>Manages only the caller's private credentials. No operation returns a secret.</summary>
public interface IAssistantPersonalKeyService
{
    /// <summary>List the caller's keys, including keys that may now only be removed.</summary>
    Task<Result<AssistantPersonalKeysOutput>> ListAsync(CancellationToken ct);

    /// <summary>Save a key for an approved provider, guarded by its last reviewed revision.</summary>
    Task<Result> SaveAsync(string provider, string apiKey, Guid revision, CancellationToken ct);

    /// <summary>Revoke one version owned by the caller, even while the assistant is disabled.</summary>
    Task<Result> RevokeAsync(Guid revision, CancellationToken ct);
}
