using JetBrains.Annotations;
using MyProject.Application.Features.Assistant.Dtos;

namespace MyProject.WebApi.Features.Admin.Dtos.AssistantSettings;

/// <summary>
/// The runtime assistant switch and why the assistant is or is not available.
/// </summary>
public class AssistantSettingsResponse
{
    /// <summary>
    /// The stored switch. False when it was never set or cannot be read.
    /// </summary>
    public bool IsEnabled { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The effective availability for users. The environment wins over the switch: DisabledByEnvironment and NotConfigured apply whatever the switch says.
    /// </summary>
    public AssistantAvailability Availability { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The configured model, or null when no provider is configured.
    /// </summary>
    public string? Model { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// When the switch last changed (UTC), or null when it was never set.
    /// </summary>
    public DateTime? UpdatedAt { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>Approved choices, credential presence and UTC daily usage. Never includes a key.</summary>
    public AssistantConfigurationResponse? Configuration { [UsedImplicitly] get; [UsedImplicitly] init; }
}
