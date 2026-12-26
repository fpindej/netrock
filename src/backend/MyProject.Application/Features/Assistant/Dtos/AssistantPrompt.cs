namespace MyProject.Application.Features.Assistant.Dtos;

/// <summary>
/// What a provider receives: fixed instructions and one user message.
/// </summary>
/// <param name="SystemPrompt">The fixed product help instructions.</param>
/// <param name="UserMessage">The user's question with its locale and optional page label.</param>
public sealed record AssistantPrompt(string SystemPrompt, string UserMessage);
