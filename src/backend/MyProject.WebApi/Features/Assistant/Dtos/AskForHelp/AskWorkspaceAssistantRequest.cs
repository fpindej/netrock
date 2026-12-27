using System.Text.Json.Serialization;
using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Assistant.Dtos.AskForHelp;

/// <summary>A question for the membership that opened this workspace.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class AskWorkspaceAssistantRequest : AskForHelpRequest
{
    /// <summary>A stale tab cannot send under a new membership, even after rejoining the same workspace.</summary>
    [JsonRequired]
    public Guid ExpectedMembershipId { get; [UsedImplicitly] init; }
}
