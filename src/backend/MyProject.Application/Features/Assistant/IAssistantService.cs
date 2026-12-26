using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Shared;

namespace MyProject.Application.Features.Assistant;

/// <summary>
/// Answers product help questions through the configured assistant provider. Read-only: it never
/// reads or changes account data and sends only the question, the locale and an optional page label.
/// </summary>
public interface IAssistantService
{
    /// <summary>
    /// Returns whether the assistant can answer right now: the environment enables it, a provider is
    /// configured and the runtime switch is on. Never contacts the provider.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The availability and, when available, the model that answers.</returns>
    Task<AssistantStatusOutput> GetStatusAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Sends one help question to the provider and returns its answer as plain text.
    /// </summary>
    /// <param name="input">The question, locale and optional page label.</param>
    /// <param name="cancellationToken">Cancellation token of the caller.</param>
    /// <param name="onText">Optional receiver for sanitized partial text. Discard it on failure.</param>
    /// <returns>The answer, or a failure when the assistant is unavailable or the provider fails.</returns>
    Task<Result<AssistantAnswerOutput>> AskAsync(AssistantQuestionInput input, CancellationToken cancellationToken,
        Func<string, CancellationToken, Task>? onText = null);
}
