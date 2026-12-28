using System.Security.Cryptography;
using System.Text.Json;
using MyProject.Application.Cryptography;
using MyProject.Application.Features.Assistant.Dtos;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>The provider, model, endpoint, protocol and payer a conversation is bound to after its first turn.</summary>
/// <param name="Provider">Catalog name of the provider.</param>
/// <param name="Model">Model identifier within the provider.</param>
/// <param name="BaseUrl">Endpoint the provider was reached at.</param>
/// <param name="Protocol">Wire protocol of the endpoint.</param>
/// <param name="Personal">Whether the member's personal key pays, rather than the platform or workspace.</param>
internal sealed record AssistantHistoryDestination(string Provider, string Model, string BaseUrl, string Protocol, bool Personal)
{
    /// <summary>Absent in v1. A versioned envelope prevents an older server from dropping the payer binding.</summary>
    public AssistantFunding? Funding { get; init; }

    /// <summary>Old rows have only a personal flag. They cannot represent a workspace payer.</summary>
    internal AssistantFundingSource Source => Funding?.Source
        ?? (Personal ? AssistantFundingSource.Personal : AssistantFundingSource.Platform);

    /// <summary>Upgrade a v1 target only when the original payer and destination still match.</summary>
    internal bool Matches(AssistantHistoryDestination candidate, Guid? previousRevision = null)
    {
        if (previousRevision is Guid previous)
        {
            // Explicit consent compares both revisions. A replacement can never switch payer or destination.
            return Funding?.Revision == previous && candidate.Funding is { Revision: not null } next
                && next.Revision != previous && this == candidate with { Funding = next with { Revision = previous } };
        }
        return Funding is not null ? this == candidate
            : Source == candidate.Source && this == candidate with { Funding = null };
    }
}

/// <summary>
/// Content version of a single-tenant conversation. A rename rotates the row revision but keeps this, so a running
/// question can still append. Unrenamed and legacy rows use the row revision itself.
/// </summary>
/// <param name="Revision">Revision of the completed turns.</param>
/// <param name="TurnCount">Turn count the version belongs to.</param>
internal sealed record AssistantHistoryContentVersion(Guid Revision, int TurnCount);

/// <summary>Sealed metadata of a single-tenant conversation, in its stored format.</summary>
/// <param name="Title">Displayed title, empty until the first turn or a rename.</param>
/// <param name="Target">Bound destination, null only while the conversation has no turns.</param>
/// <param name="Content">Content version, present after a rename.</param>
internal sealed record AssistantHistoryLegacyMetadata(string Title, AssistantHistoryDestination? Target,
    AssistantHistoryContentVersion? Content = null);

/// <summary>
/// Sealed metadata of a workspace conversation. The envelope binds it to the row revision, so every change reseals
/// it, and an older copy can never be replayed onto the row.
/// </summary>
/// <param name="Title">Displayed title, empty until the first turn or a rename.</param>
/// <param name="Target">Bound destination, null only while the conversation has no turns.</param>
/// <param name="ContentRevision">Rotated by every appended turn and kept by a rename.</param>
/// <param name="TurnCount">Turn count this metadata was sealed for.</param>
internal sealed record WorkspaceHistoryMetadata(string Title, AssistantHistoryDestination? Target, Guid ContentRevision,
    int TurnCount);

/// <summary>Everything a workspace history ciphertext is bound to apart from its position and revision.</summary>
/// <param name="TenantId">Workspace of the conversation.</param>
/// <param name="MembershipId">The only membership that owns the conversation.</param>
/// <param name="AccountId">Account of that membership.</param>
/// <param name="ConversationId">The conversation.</param>
internal readonly record struct WorkspaceHistoryBinding(Guid TenantId, Guid MembershipId, Guid AccountId, Guid ConversationId);

/// <summary>
/// Seals and opens assistant history with the history key. Pure: no database, clock or request state, so an offline
/// migration can open a single-tenant conversation and reseal it for a workspace membership with the same key.
/// <para>
/// The two formats never open each other. The single-tenant envelope keeps its stored property names. The workspace
/// envelope uses disjoint names and a format marker, so a ciphertext from one table cannot be copied into the other.
/// Metadata is position 0 and bound to the row revision; turns are positions from 1 and bound to no revision, because
/// they are immutable. Open returns null for any mismatch, malformed value or failed authentication.
/// </para>
/// </summary>
internal sealed class AssistantHistoryCodec(ISecretEncryptionService encryption)
{
    /// <summary>Marks the workspace envelope, version 1.</summary>
    internal const string WorkspaceFormat = "assistant-history/workspace/v1";

    private const string FundedFormat = "assistant-history/workspace/v2";

    private static string FormatFor<T>(T payload) =>
        payload is WorkspaceHistoryMetadata { Target.Funding: not null } ? FundedFormat : WorkspaceFormat;

    private const string MetadataKind = "metadata";
    private const string TurnKind = "turn";

    private sealed record LegacyEnvelope<T>(Guid UserId, Guid ConversationId, int Sequence, T Value);

    private sealed record WorkspaceEnvelope<T>(string Format, string Kind, Guid Tenant, Guid Membership, Guid Account,
        Guid Conversation, int Position, Guid RowRevision, T Payload);

    /// <summary>
    /// Seals a single-tenant value in the retired stored format. Sequence 0 is the metadata, 1 and up are turns.
    /// Nothing writes this format any more; it is kept beside <see cref="OpenLegacy{T}"/> so tests can reproduce
    /// existing rows for the offline conversion.
    /// </summary>
    internal string SealLegacy<T>(Guid userId, Guid conversationId, int sequence, T value) =>
        encryption.Encrypt(JsonSerializer.Serialize(new LegacyEnvelope<T>(userId, conversationId, sequence, value)));

    /// <summary>Opens a single-tenant value, or null unless it was sealed for exactly this owner, conversation and sequence.</summary>
    internal T? OpenLegacy<T>(Guid userId, Guid conversationId, int sequence, string ciphertext) where T : class
    {
        var envelope = Open<LegacyEnvelope<T>>(ciphertext);
        return envelope is not null && userId != Guid.Empty && envelope.UserId == userId
            && envelope.ConversationId == conversationId && envelope.Sequence == sequence ? envelope.Value : null;
    }

    /// <summary>Seals workspace metadata for the row revision it is written with.</summary>
    internal string SealWorkspaceMetadata(WorkspaceHistoryBinding binding, Guid rowRevision, WorkspaceHistoryMetadata metadata) =>
        SealWorkspace(binding, MetadataKind, 0, rowRevision, metadata);

    /// <summary>Opens workspace metadata, or null unless it matches the binding and the current row revision.</summary>
    internal WorkspaceHistoryMetadata? OpenWorkspaceMetadata(WorkspaceHistoryBinding binding, Guid rowRevision, string ciphertext) =>
        rowRevision == Guid.Empty ? null : OpenWorkspace<WorkspaceHistoryMetadata>(binding, MetadataKind, 0, rowRevision, ciphertext);

    /// <summary>Seals one workspace turn at its position, starting at 1.</summary>
    internal string SealWorkspaceTurn<T>(WorkspaceHistoryBinding binding, int sequence, T turn) =>
        sequence < 1
            ? throw new ArgumentOutOfRangeException(nameof(sequence), "A turn starts at sequence 1.")
            : SealWorkspace(binding, TurnKind, sequence, Guid.Empty, turn);

    /// <summary>Opens one workspace turn, or null unless it matches the binding and position.</summary>
    internal T? OpenWorkspaceTurn<T>(WorkspaceHistoryBinding binding, int sequence, string ciphertext) where T : class =>
        sequence < 1 ? null : OpenWorkspace<T>(binding, TurnKind, sequence, Guid.Empty, ciphertext);

    private string SealWorkspace<T>(WorkspaceHistoryBinding binding, string kind, int position, Guid rowRevision, T payload)
    {
        if (!IsComplete(binding))
        {
            throw new ArgumentException("A workspace history binding needs every identifier.", nameof(binding));
        }

        return encryption.Encrypt(JsonSerializer.Serialize(new WorkspaceEnvelope<T>(FormatFor(payload), kind,
            binding.TenantId, binding.MembershipId, binding.AccountId, binding.ConversationId, position, rowRevision, payload)));
    }

    private T? OpenWorkspace<T>(WorkspaceHistoryBinding binding, string kind, int position, Guid rowRevision,
        string ciphertext) where T : class
    {
        var envelope = Open<WorkspaceEnvelope<T>>(ciphertext);
        return envelope is not null && IsComplete(binding)
            && envelope.Format == FormatFor(envelope.Payload) && envelope.Kind == kind
            && envelope.Tenant == binding.TenantId && envelope.Membership == binding.MembershipId
            && envelope.Account == binding.AccountId && envelope.Conversation == binding.ConversationId
            && envelope.Position == position && envelope.RowRevision == rowRevision
                ? envelope.Payload : null;
    }

    private static bool IsComplete(WorkspaceHistoryBinding binding) =>
        binding.TenantId != Guid.Empty && binding.MembershipId != Guid.Empty && binding.AccountId != Guid.Empty
        && binding.ConversationId != Guid.Empty;

    private T? Open<T>(string ciphertext) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(encryption.Decrypt(ciphertext));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException or FormatException or ArgumentException
            or NotSupportedException)
        {
            return null;
        }
    }
}
