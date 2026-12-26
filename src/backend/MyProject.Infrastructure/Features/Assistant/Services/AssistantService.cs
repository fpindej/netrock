using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>
/// Answers help questions through the configured <see cref="IAssistantProvider"/>. Checks availability
/// before contacting the provider and checks the switch again before returning an answer, so an answer
/// produced while the assistant was turned off is discarded. Never logs questions or answers.
/// </summary>
internal sealed class AssistantService(
    IOptions<AssistantOptions> options,
    IAssistantSettingsService settingsService,
    IAssistantProvider provider,
    ILogger<AssistantService> logger) : IAssistantService
{
    /// <inheritdoc />
    public async Task<AssistantStatusOutput> GetStatusAsync(CancellationToken cancellationToken)
    {
        var availability = await ResolveAsync(cancellationToken);

        return availability is AssistantAvailability.Available
            ? new AssistantStatusOutput(true, options.Value.Model)
            : new AssistantStatusOutput(false, null);
    }

    /// <inheritdoc />
    public async Task<Result<AssistantAnswerOutput>> AskAsync(
        AssistantQuestionInput input, CancellationToken cancellationToken)
    {
        var availability = await ResolveAsync(cancellationToken);

        if (availability is not AssistantAvailability.Available)
        {
            logger.LogInformation("Assistant question refused: {Availability}", availability);
            return Result<AssistantAnswerOutput>.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound);
        }

        var completion = await provider.CompleteAsync(AssistantPromptBuilder.Build(input), cancellationToken);

        if (!completion.IsSuccess)
        {
            return Result<AssistantAnswerOutput>.Failure(
                completion.Error ?? ErrorMessages.Assistant.ProviderFailed,
                completion.ErrorType ?? ErrorType.DependencyFailed);
        }

        if (!await settingsService.IsTurnedOnAsync(cancellationToken))
        {
            logger.LogInformation("Assistant was turned off while a question was in flight, answer discarded");
            return Result<AssistantAnswerOutput>.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound);
        }

        var answer = AssistantAnswerSanitizer.Sanitize(completion.Value.Text);

        if (answer.Length == 0)
        {
            logger.LogWarning("Assistant provider returned no usable text");
            return Result<AssistantAnswerOutput>.Failure(ErrorMessages.Assistant.NoAnswer, ErrorType.DependencyFailed);
        }

        return Result<AssistantAnswerOutput>.Success(new AssistantAnswerOutput(answer, completion.Value.Model));
    }

    private async Task<AssistantAvailability> ResolveAsync(CancellationToken cancellationToken) =>
        AssistantAvailabilityRules.FromConfiguration(options.Value)
        ?? (await settingsService.IsTurnedOnAsync(cancellationToken)
            ? AssistantAvailability.Available
            : AssistantAvailability.TurnedOff);
}
