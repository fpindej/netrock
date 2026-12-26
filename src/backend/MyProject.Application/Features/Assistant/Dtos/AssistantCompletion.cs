namespace MyProject.Application.Features.Assistant.Dtos;

/// <summary>
/// The text a provider returned and the model that produced it.
/// </summary>
/// <param name="Text">The completion text, unsanitized.</param>
/// <param name="Model">The model identifier the provider reported.</param>
public sealed record AssistantCompletion(string Text, string Model)
{
    /// <summary>Public provider name.</summary>
    public string? Provider { get; init; }
}
