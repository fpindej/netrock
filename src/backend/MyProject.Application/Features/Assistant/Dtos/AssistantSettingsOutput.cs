namespace MyProject.Application.Features.Assistant.Dtos;

/// <summary>
/// The assistant switch and the state that decides whether it takes effect.
/// </summary>
/// <param name="IsEnabled">The stored runtime switch; <c>false</c> when it was never set or cannot be read.</param>
/// <param name="Availability">The effective availability for users.</param>
/// <param name="Model">The configured model, or <c>null</c> when none is configured.</param>
/// <param name="UpdatedAt">When the switch last changed (UTC), or <c>null</c> when it was never set.</param>
public sealed record AssistantSettingsOutput(
    bool IsEnabled,
    AssistantAvailability Availability,
    string? Model,
    DateTime? UpdatedAt);
