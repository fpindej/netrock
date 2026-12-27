using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Shared;

namespace MyProject.Application.Features.Assistant;

/// <summary>
/// Manages only the caller's private credentials. No operation returns a secret. Listing and removal act on
/// the signed-in account alone; saving needs a live grant and the deployment policy.
/// </summary>
public interface IAssistantPersonalKeyService
{
    /// <summary>
    /// List the signed-in account's key metadata, including keys that may now only be removed. Needs no permission
    /// or membership; whether a key is usable still follows the caller's current assistant permissions and policy.
    /// </summary>
    Task<Result<AssistantPersonalKeysOutput>> ListAsync(CancellationToken ct);

    /// <summary>List only the caller's keys for providers authorized in this workspace.</summary>
    Task<Result<AssistantPersonalKeysOutput>> ListWorkspaceKeysAsync(CancellationToken ct);

    /// <summary>Save an account credential under the original membership's live permissions and limits.</summary>
    Task<Result> SaveWorkspaceKeyAsync(Guid membershipId, string provider, string apiKey, Guid revision, CancellationToken ct);

    /// <summary>Save a key for an approved provider, guarded by its last reviewed revision.</summary>
    Task<Result> SaveAsync(string provider, string apiKey, Guid revision, CancellationToken ct);

    /// <summary>
    /// Remove the signed-in account's key with exactly this revision, even without any permission or membership and
    /// while the assistant is disabled. Another account's revision and a replaced revision both fail as a conflict.
    /// </summary>
    Task<Result> RevokeAsync(Guid revision, CancellationToken ct);
}
