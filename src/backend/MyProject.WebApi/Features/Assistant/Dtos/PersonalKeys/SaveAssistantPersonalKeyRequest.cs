namespace MyProject.WebApi.Features.Assistant.Dtos.PersonalKeys;

/// <summary>One write-only personal key for a server-approved provider.</summary>
public sealed class SaveAssistantPersonalKeyRequest
{
    /// <summary>Provider name from the server catalog, never a URL.</summary>
    public required string Provider { get; init; }

    /// <summary>New secret sent only on save.</summary>
    public required string ApiKey { get; init; }

    /// <summary>The selected revision to replace. Pass an empty GUID for a new key.</summary>
    public required Guid Revision { get; init; }
}
