using Microsoft.Extensions.Logging;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Tenancy;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>
/// Answers help questions through the configured <see cref="IAssistantProvider"/>. Checks availability
/// before contacting the provider, watches the switch while the provider works and cancels the request
/// when the assistant is turned off, and checks the switch again before returning an answer, so no answer
/// is delivered once the assistant is off. Never logs questions or answers.
/// <para>
/// A help question requires an admitted workspace, a live member grant and a separate quota reservation.
/// The system scope can never dispatch a provider request. A request with no tenant scope can dispatch only the
/// fixed operator connection test, after the settings service rechecked the session and the platform permission
/// in the transaction that reserved it. Help questions never run outside an admitted workspace scope.
/// </para>
/// </summary>
internal sealed class AssistantService(
    IAssistantSettingsService settingsService,
    IAssistantProvider provider,
    ITenantContext tenantContext,
    TimeProvider timeProvider,
    ILogger<AssistantService> logger,
    IAssistantHistoryService? history = null,
    WorkspaceAssistantAccess? workspace = null) : IAssistantService
{
    /// <summary>
    /// How often the switch is read again while the provider is working on an answer.
    /// </summary>
    internal static readonly TimeSpan SwitchRecheckInterval = TimeSpan.FromSeconds(2);

    /// <summary>The fixed message of the operator connection test. Callers can never replace it.</summary>
    private static readonly AssistantQuestionInput ConnectionTest = new("How do I open Settings?", "en", null);

    /// <inheritdoc />
    public async Task<AssistantStatusOutput> GetStatusAsync(CancellationToken cancellationToken)
    {
        if (!IsAdmittedWorkspace())
        {
            return new AssistantStatusOutput(false, null);
        }

        return await settingsService.GetStatusAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<Result<AssistantAnswerOutput>> AskAsync(
        AssistantQuestionInput input, CancellationToken cancellationToken,
        Func<string, CancellationToken, Task>? onText = null)
    {
        if (!IsAdmittedWorkspace())
        {
            logger.LogWarning("Assistant question refused outside an admitted scope ({ScopeKind})",
                tenantContext.Current.Kind);
            return NotAvailable();
        }

        AssistantHistoryContext? context = null;
        var prompt = AssistantPromptBuilder.Build(input, workspace: true);
        if (input.ConversationId is Guid id)
        {
            if (history is null || input.Provider is null || input.Model is null || input.Funding is not { } funding)
            {
                return NotAvailable();
            }

            var prepared = input.FundingSource is null
                ? await history.PrepareAsync(id, input.Provider, input.Model, input.PersonalKeyRevision.HasValue, cancellationToken)
                : await history.PrepareAsync(id, input.Provider, input.Model, funding, input.PreviousCredentialRevision, cancellationToken);
            if (!prepared.IsSuccess || prepared.Value is null)
            {
                return Result<AssistantAnswerOutput>.Failure(prepared.Error ?? ErrorMessages.Assistant.NotAvailable, prepared.ErrorType ?? ErrorType.NotFound);
            }
            context = prepared.Value;
            if (input.FundingSource is null && context.Funding is { } pinned)
            {
                if (pinned.Source != funding.Source || (funding.Revision.HasValue && funding != pinned))
                {
                    return Result<AssistantAnswerOutput>.Failure(ErrorMessages.Assistant.HistoryConflict, ErrorType.Conflict);
                }
                input = input with { FundingSource = pinned.Source, CredentialRevision = pinned.Revision, PersonalKeyRevision = null };
            }
            else if (input.FundingSource is null)
            {
                context = context with { Funding = funding, Legacy = true };
            }
            prompt = prompt with { History = context.Turns.Select(t => new AssistantTurn(t.Question, t.Answer)).ToArray() };
        }

        var reservation = await settingsService.ReserveAsync(input, cancellationToken);
        if (!reservation.IsSuccess)
        {
            return Result<AssistantAnswerOutput>.Failure(reservation.Error ?? ErrorMessages.Assistant.NotAvailable, reservation.ErrorType ?? ErrorType.NotFound);
        }

        var answered = await AnswerAsync(prompt, IsAdmittedWorkspace, cancellationToken, onText);
        if (!answered.IsSuccess)
        {
            return answered;
        }

        var output = answered.Value;
        if (context is not null)
        {
            var saved = await history!.AppendAsync(context, input.Question, output, cancellationToken);
            if (!saved.IsSuccess)
            {
                return Result<AssistantAnswerOutput>.Failure(saved.Error ?? ErrorMessages.Assistant.HistoryConflict, saved.ErrorType ?? ErrorType.Conflict);
            }
        }
        return Result<AssistantAnswerOutput>.Success(output);
    }

    /// <inheritdoc />
    public async Task<Result> TestConnectionAsync(CancellationToken cancellationToken)
    {
        if (!IsPlatformScope())
        {
            logger.LogWarning("Assistant connection test refused outside a platform request ({ScopeKind})",
                tenantContext.Current.Kind);
            return Result.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound);
        }

        var reservation = await settingsService.ReserveConnectionTestAsync(cancellationToken);
        if (!reservation.IsSuccess)
        {
            return reservation;
        }

        var answered = await AnswerAsync(AssistantPromptBuilder.Build(ConnectionTest), IsPlatformScope, cancellationToken);
        return answered.IsSuccess ? Result.Success()
            : Result.Failure(answered.Error ?? ErrorMessages.Assistant.ProviderFailed, answered.ErrorType ?? ErrorType.DependencyFailed);
    }

    /// <summary>
    /// The one completion routine of every reserved request: call the provider while the switch is watched, then
    /// refuse when the switch turned off or the scope no longer holds, and return only sanitized, nonempty text.
    /// </summary>
    private async Task<Result<AssistantAnswerOutput>> AnswerAsync(AssistantPrompt prompt, Func<bool> inScope,
        CancellationToken cancellationToken, Func<string, CancellationToken, Task>? onText = null)
    {
        var (completion, turnedOff) = await CompleteWhileOnAsync(prompt, cancellationToken, onText);

        if (turnedOff || !inScope() || !await IsStillOnAsync(cancellationToken))
        {
            // Neutral on purpose: the switch, the connection, the member's grant or a failed recheck can stop it.
            logger.LogInformation("Assistant answer withdrawn because a recheck did not confirm the request");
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

        return Result<AssistantAnswerOutput>.Success(
            new AssistantAnswerOutput(answer, completion.Value.Model) { Provider = completion.Value.Provider });
    }

    /// <summary>
    /// Calls the provider while a watcher rereads the switch every <see cref="SwitchRecheckInterval"/>.
    /// When the switch reads off (or cannot be read), the provider request is cancelled.
    /// </summary>
    /// <returns>The completion, or <c>null</c> when it was cancelled, and whether the switch turned off.</returns>
    private async Task<(Result<AssistantCompletion>? Completion, bool TurnedOff)> CompleteWhileOnAsync(
        AssistantPrompt prompt, CancellationToken cancellationToken,
        Func<string, CancellationToken, Task>? onText)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        // The watcher and the delivery gate share a scoped settings DbContext.
        using var gate = new SemaphoreSlim(1, 1);
        var lastConfirmed = timeProvider.GetTimestamp();
        var blocked = false;
        var watcher = WatchSwitchAsync();
        var sanitizer = new AssistantAnswerSanitizer();

        // Delivery also checks the deadline in case a busy scheduler delays the watcher.
        // Never use a stale confirmation while a refresh is in flight.
        async Task CheckSwitchAsync(CancellationToken token)
        {
            await gate.WaitAsync(token);
            try
            {
                if (blocked || timeProvider.GetElapsedTime(lastConfirmed) < SwitchRecheckInterval)
                {
                    return;
                }

                if (await IsStillOnAsync(token))
                {
                    Volatile.Write(ref lastConfirmed, timeProvider.GetTimestamp());
                }
                else
                {
                    blocked = true;
                    await stop.CancelAsync();
                }
            }
            finally
            {
                gate.Release();
            }
        }

        async Task WatchSwitchAsync()
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    var remaining = SwitchRecheckInterval - timeProvider.GetElapsedTime(Volatile.Read(ref lastConfirmed));
                    if (remaining > TimeSpan.Zero)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)),
                            timeProvider, stop.Token);
                    }

                    await CheckSwitchAsync(stop.Token);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                // The caller cancelled or the provider finished.
            }
        }

        async Task DeliverAsync(string fragment, CancellationToken token)
        {
            var delta = sanitizer.Append(fragment);
            if (delta.Length == 0)
            {
                return;
            }

            if (timeProvider.GetElapsedTime(Volatile.Read(ref lastConfirmed)) >= SwitchRecheckInterval)
            {
                await CheckSwitchAsync(token);
            }

            stop.Token.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            await onText!(delta, token);
        }

        Result<AssistantCompletion>? completion = null;

        try
        {
            completion = await provider.CompleteAsync(prompt, stop.Token, onText is null ? null : DeliverAsync);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Cancelled by the watcher: the switch turned off.
        }
        finally
        {
            // Stop the watcher and wait for it, so the context is never used by two reads at once.
            await stop.CancelAsync();
            await watcher;
        }

        return (completion, blocked);
    }

    /// <summary>
    /// Rereads the switch and the live grant. A failed read fails closed (off), so the answer stops instead of
    /// streaming unwatched. A cancelled request still ends as cancellation, never as a read failure.
    /// </summary>
    private async Task<bool> IsStillOnAsync(CancellationToken token)
    {
        try
        {
            return await settingsService.IsTurnedOnAsync(token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
        {
            token.ThrowIfCancellationRequested();
            // Only the type: database and provider exception messages can carry request details.
            logger.LogError("Assistant recheck failed ({ExceptionType}), answer withdrawn", ex.GetType().Name);
            return false;
        }
    }

    // Only an explicitly classified platform request may send the fixed prompt. The settings service authorizes the caller live before any reservation.
    private bool IsPlatformScope() => tenantContext.Current.Kind == TenantScopeKind.Platform;

    private bool IsAdmittedWorkspace() =>
        tenantContext.Current.Kind == TenantScopeKind.Tenant && workspace?.IsAdmitted == true;

    private static Result<AssistantAnswerOutput> NotAvailable() =>
        Result<AssistantAnswerOutput>.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound);
}
