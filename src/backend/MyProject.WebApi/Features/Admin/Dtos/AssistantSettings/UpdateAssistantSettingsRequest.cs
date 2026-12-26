using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Admin.Dtos.AssistantSettings;

/// <summary>
/// Request body for turning the assistant on or off.
/// </summary>
public class UpdateAssistantSettingsRequest
{
    /// <summary>
    /// Whether the assistant should be on.
    /// </summary>
    public bool IsEnabled { [UsedImplicitly] get; [UsedImplicitly] init; }
}
