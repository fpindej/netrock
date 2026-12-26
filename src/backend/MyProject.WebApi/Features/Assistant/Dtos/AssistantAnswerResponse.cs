using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Assistant.Dtos;

/// <summary>
/// An assistant answer with model attribution.
/// </summary>
public class AssistantAnswerResponse
{
    /// <summary>
    /// The answer as plain text. Untrusted model output: render it as text, never as HTML or Markdown.
    /// </summary>
    public string Answer { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>
    /// The model that wrote the answer, for attribution.
    /// </summary>
    public string Model { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>Public name of the provider that answered.</summary>
    public string? Provider { [UsedImplicitly] get; [UsedImplicitly] init; }
}
