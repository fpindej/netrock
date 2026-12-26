using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Shared;

namespace MyProject.Application.Features.Assistant;

/// <summary>
/// Adapter to one AI provider protocol. The assistant depends only on this interface, so a provider
/// can be replaced without touching the feature. Implementations hold their own credentials, enforce
/// their timeout and never retry a request, since every request is billed.
/// </summary>
public interface IAssistantProvider
{
    /// <summary>
    /// Requests one completion for the prompt.
    /// </summary>
    /// <param name="prompt">The system instructions and the user message.</param>
    /// <param name="cancellationToken">Cancellation token of the caller.</param>
    /// <param name="onText">Optional receiver for untrusted text fragments, awaited in order.</param>
    /// <returns>The completion text and the model that produced it, or a provider failure.</returns>
    Task<Result<AssistantCompletion>> CompleteAsync(AssistantPrompt prompt, CancellationToken cancellationToken,
        Func<string, CancellationToken, Task>? onText = null);
}
