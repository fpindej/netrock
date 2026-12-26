namespace MyProject.WebApi.Features.Assistant.Dtos.PersonalKeys;

/// <summary>Personal key policy and caller-owned credential metadata.</summary>
public sealed class AssistantPersonalKeysResponse
{
    /// <summary>Whether the deployment allows the caller to save or use a personal key.</summary>
    public bool Allowed { get; init; }

    /// <summary>Only the caller's own credentials, including those available only for removal.</summary>
    public required IReadOnlyList<AssistantPersonalKeyResponse> Keys { get; init; }
}

/// <summary>Public metadata about a personal key. The secret is never returned.</summary>
public sealed class AssistantPersonalKeyResponse
{
    /// <summary>Server-approved provider name when saved.</summary>
    public required string Provider { get; init; }

    /// <summary>Unique version required for use, replacement or removal.</summary>
    public Guid Revision { get; init; }

    /// <summary>Whether the key matches current policy and destination. This does not test the provider.</summary>
    public bool Usable { get; init; }
}
