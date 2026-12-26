using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>
/// Answers help questions through the configured <see cref="IAssistantProvider"/>. Checks availability
/// before contacting the provider, watches the switch while the provider works and cancels the request
/// when the assistant is turned off, and checks the switch again before returning an answer, so no answer
/// is delivered once the assistant is off. Never logs questions or answers.
/// <para>
/// Multitenancy seam: answers only in the trusted <see cref="TenantScope.SingleTenant"/> request scope from
/// <see cref="ITenantContext"/>. Any other scope (unresolved, system or a tenant) is refused before the
/// provider is contacted, until per-tenant settings exist under the global switch.
/// </para>
/// </summary>
internal sealed class AssistantService(
    IOptions<AssistantOptions> options,
    IAssistantSettingsService settingsService,
    IAssistantProvider provider,
    ITenantContext tenantContext,
    TimeProvider timeProvider,
    ILogger<AssistantService> logger) : IAssistantService
{
    /// <summary>
    /// How often the switch is read again while the provider is working on an answer.
    /// </summary>
    internal static readonly TimeSpan SwitchRecheckInterval = TimeSpan.FromSeconds(2);

    /// <inheritdoc />
    public async Task<AssistantStatusOutput> GetStatusAsync(CancellationToken cancellationToken)
    {
        if (!IsSupportedScope())
        {
            return new AssistantStatusOutput(false, null);
        }

        var availability = await ResolveAsync(cancellationToken);

        return availability is AssistantAvailability.Available
            ? new AssistantStatusOutput(true, options.Value.Model)
            : new AssistantStatusOutput(false, null);
    }

    /// <inheritdoc />
    public async Task<Result<AssistantAnswerOutput>> AskAsync(
        AssistantQuestionInput input, CancellationToken cancellationToken)
    {
        if (!IsSupportedScope())
        {
            logger.LogWarning("Assistant question refused outside the single-tenant scope ({ScopeKind})",
                tenantContext.Current.Kind);
            return NotAvailable();
        }

        var availability = await ResolveAsync(cancellationToken);

        if (availability is not AssistantAvailability.Available)
        {
            logger.LogInformation("Assistant question refused: {Availability}", availability);
            return NotAvailable();
        }

        var (completion, turnedOff) = await CompleteWhileOnAsync(AssistantPromptBuilder.Build(input), cancellationToken);

        if (turnedOff || !await settingsService.IsTurnedOnAsync(cancellationToken))
        {
            logger.LogInformation("Assistant was turned off while a question was in flight, answer stopped");
            return NotAvailable();
        }

        if (completion is not { IsSuccess: true })
        {
            return Result<AssistantAnswerOutput>.Failure(
                completion?.Error ?? ErrorMessages.Assistant.ProviderFailed,
                completion?.ErrorType ?? ErrorType.DependencyFailed);
        }

        var answer = AssistantAnswerSanitizer.Sanitize(completion.Value.Text);

        if (answer.Length == 0)
        {
            logger.LogWarning("Assistant provider returned no usable text");
            return Result<AssistantAnswerOutput>.Failure(ErrorMessages.Assistant.NoAnswer, ErrorType.DependencyFailed);
        }

        return Result<AssistantAnswerOutput>.Success(new AssistantAnswerOutput(answer, completion.Value.Model));
    }

    /// <summary>
    /// Calls the provider while a watcher rereads the switch every <see cref="SwitchRecheckInterval"/>.
    /// When the switch reads off (or cannot be read), the provider request is cancelled.
    /// </summary>
    /// <returns>The completion, or <c>null</c> when it was cancelled, and whether the switch turned off.</returns>
    private async Task<(Result<AssistantCompletion>? Completion, bool TurnedOff)> CompleteWhileOnAsync(
        AssistantPrompt prompt, CancellationToken cancellationToken)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var watcher = WatchSwitchAsync(stop);
        bool turnedOff;
        Result<AssistantCompletion>? completion = null;

        try
        {
            completion = await provider.CompleteAsync(prompt, stop.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Cancelled by the watcher: the switch turned off.
        }
        finally
        {
            // Stop the watcher and wait for it, so the context is never used by two reads at once.
            await stop.CancelAsync();
            turnedOff = await watcher;
        }

        return (completion, turnedOff);
    }

    /// <summary>
    /// Rereads the switch until it reads off or <paramref name="stop"/> is cancelled.
    /// </summary>
    /// <returns><c>true</c> when the switch read off and the provider request was cancelled.</returns>
    private async Task<bool> WatchSwitchAsync(CancellationTokenSource stop)
    {
        try
        {
            while (true)
            {
                await Task.Delay(SwitchRecheckInterval, timeProvider, stop.Token);

                if (!await settingsService.IsTurnedOnAsync(stop.Token))
                {
                    await stop.CancelAsync();
                    return true;
                }
            }
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private bool IsSupportedScope() => tenantContext.Current.Kind is TenantScopeKind.SingleTenant;

    private static Result<AssistantAnswerOutput> NotAvailable() =>
        Result<AssistantAnswerOutput>.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound);

    private async Task<AssistantAvailability> ResolveAsync(CancellationToken cancellationToken) =>
        AssistantAvailabilityRules.FromConfiguration(options.Value)
        ?? (await settingsService.IsTurnedOnAsync(cancellationToken)
            ? AssistantAvailability.Available
            : AssistantAvailability.TurnedOff);
}
