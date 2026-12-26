namespace MyProject.Application.Features.Assistant.Dtos;

/// <summary>
/// What a provider receives: fixed instructions and one user message.
/// </summary>
/// <param name="SystemPrompt">The fixed product help instructions.</param>
/// <param name="UserMessage">The user's question with its locale and optional page label.</param>
public sealed record AssistantPrompt(string SystemPrompt, string UserMessage)
{
    /// <summary>Bounded, owner-scoped context for a saved conversation.</summary>
    public IReadOnlyList<AssistantTurn> History { get; init; } = [];
}

/// <summary>One previously completed exchange.</summary>
public sealed record AssistantTurn(string Question, string Answer);
