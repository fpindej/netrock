namespace MyProject.Application.Features.Assistant.Dtos;

/// <summary>
/// Whether the assistant can answer for users right now.
/// </summary>
/// <param name="IsAvailable">Whether the environment, the provider configuration and the switch all allow it.</param>
/// <param name="Model">The configured model when available; otherwise <c>null</c>.</param>
public sealed record AssistantStatusOutput(bool IsAvailable, string? Model)
{
    /// <summary>Public name of the selected provider.</summary>
    public string? Provider { get; init; }
}
