namespace MyProject.Application.Features.Assistant.Dtos;

/// <summary>
/// A plain-text answer and the model that wrote it, for attribution.
/// </summary>
/// <param name="Answer">The answer text. Untrusted model output: clients render it as text only.</param>
/// <param name="Model">The model identifier the provider reported.</param>
public sealed record AssistantAnswerOutput(string Answer, string Model)
{
    /// <summary>Public provider name.</summary>
    public string? Provider { get; init; }
}
