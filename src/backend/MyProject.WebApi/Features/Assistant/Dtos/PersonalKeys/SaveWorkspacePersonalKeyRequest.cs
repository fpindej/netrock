using System.Text.Json.Serialization;

namespace MyProject.WebApi.Features.Assistant.Dtos.PersonalKeys;

/// <summary>A personal credential saved from a specific membership's settings.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class SaveWorkspacePersonalKeyRequest : SaveAssistantPersonalKeyRequest
{
    /// <summary>The membership that displayed the form, checked again before saving.</summary>
    public required Guid ExpectedMembershipId { get; init; }
}
