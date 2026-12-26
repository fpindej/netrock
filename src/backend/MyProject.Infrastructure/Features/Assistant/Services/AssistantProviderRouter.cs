using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>Dispatches only the protocol approved during reservation. Never retries or changes payer.</summary>
internal sealed class AssistantProviderRouter(
    AssistantConnection connection, AnthropicMessagesProvider anthropic, OpenAiChatProvider openAi) : IAssistantProvider
{
    /// <inheritdoc />
    public Task<Result<AssistantCompletion>> CompleteAsync(AssistantPrompt prompt, CancellationToken cancellationToken,
        Func<string, CancellationToken, Task>? onText = null) =>
        connection.Settings?.Protocol switch
        {
            "Anthropic" => anthropic.CompleteAsync(prompt, cancellationToken, onText),
            "OpenAI" => openAi.CompleteAsync(prompt, cancellationToken, onText),
            _ => Task.FromResult(Result<AssistantCompletion>.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound))
        };
}
