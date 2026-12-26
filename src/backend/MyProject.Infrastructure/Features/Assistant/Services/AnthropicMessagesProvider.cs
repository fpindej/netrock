using Anthropic;
using Anthropic.Exceptions;
using Anthropic.Models.Messages;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>
/// <see cref="IAssistantProvider"/> over the Anthropic Messages API (<c>POST /v1/messages</c>), with the
/// key, model and timeout from <see cref="AssistantOptions"/>. One request per question, never retried
/// (the HTTP client has no resilience handler). Logs status codes, error types and durations only: never
/// the key, the prompt or the answer.
/// </summary>
internal sealed class AnthropicMessagesProvider(
    HttpClient httpClient,
    AssistantConnection connection,
    TimeProvider timeProvider,
    ILogger<AnthropicMessagesProvider> logger) : IAssistantProvider
{
    /// <inheritdoc />
    public async Task<Result<AssistantCompletion>> CompleteAsync(
        AssistantPrompt prompt, CancellationToken cancellationToken,
        Func<string, CancellationToken, Task>? onText = null)
    {
        if (connection.Settings is not { Enabled: true, IsConfigured: true } settings)
        {
            return Failure(ErrorMessages.Assistant.NotAvailable);
        }
        // Consume a single reservation and release the scoped reference to the key.
        connection.Settings = null;
        using var timeout = new CancellationTokenSource(settings.Timeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);

        var started = timeProvider.GetTimestamp();
        var delivering = false;

        // A downstream write failure must escape the provider's transport error handlers.
        async Task DeliverAsync(string fragment, CancellationToken token)
        {
            delivering = true;
            await onText!(fragment, token);
            token.ThrowIfCancellationRequested();
            delivering = false;
        }

        try
        {
            // The typed client is dedicated to this single reservation. Disposing the SDK also
            // releases this HttpClient, while the factory retains its pooled transport.
            using var client = new AnthropicClient
            {
                HttpClient = httpClient,
                BaseUrl = settings.BaseUrl.TrimEnd('/'),
                ApiKey = settings.ApiKey,
                MaxRetries = 0,
                Timeout = settings.Timeout,
                OpenTelemetry = false
            };
            var request = new MessageCreateParams
            {
                Model = settings.Model,
                MaxTokens = settings.MaxOutputTokens,
                System = prompt.SystemPrompt,
                Messages = [.. prompt.History.SelectMany(turn => new MessageParam[]
                {
                    new UserMessageParam { Content = turn.Question },
                    new AssistantMessageParam { Content = turn.Answer }
                }), new UserMessageParam { Content = prompt.UserMessage }],
                OutputConfig = settings.Effort.Length > 0 ? new OutputConfig { Effort = settings.Effort } : null
            };
            var events = client.Messages.CreateStreaming(request, linked.Token);
            return await ReadStreamAsync(events, settings, onText is null ? null : DeliverAsync, started, linked.Token);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested || !delivering)
        {
            logger.LogWarning("Assistant provider timed out after {ElapsedMs} ms", Elapsed(started));
            return Failure(ErrorMessages.Assistant.ProviderTimeout);
        }
        catch (AnthropicApiException ex) when (!delivering)
        {
            logger.LogWarning("Assistant provider returned HTTP {StatusCode}", (int)ex.StatusCode);
            return Failure(ErrorMessages.Assistant.ProviderFailed);
        }
        catch (Exception ex) when (!delivering && ex is (AnthropicException or JsonException or IOException or InvalidOperationException or ArgumentException or FormatException))
        {
            logger.LogWarning("Assistant provider stream was unreadable or invalid");
            return Failure(ErrorMessages.Assistant.ProviderFailed);
        }
    }

    private async Task<Result<AssistantCompletion>> ReadStreamAsync(
        IAsyncEnumerable<RawMessageStreamEvent> events, AssistantOptions settings, Func<string, CancellationToken, Task>? onText, long startTime,
        CancellationToken token)
    {
        var model = settings.Model;
        var text = new ProviderAnswerBuffer(settings.ApiKey);
        long? inputTokens = null;
        long? outputTokens = null;
        var started = false;
        var newBlock = false;
        var inTextBlock = false;
        string? stopReason = null;

        await foreach (var item in events.WithCancellation(token))
        {
            token.ThrowIfCancellationRequested();
            string? fragment;
            switch (item.Value)
            {
                case RawMessageStartEvent start when !started:
                    started = true;
                    inputTokens = start.Message.Usage?.InputTokens;
                    string reported = start.Message.Model;
                    if (text.ContainsKeyPrefix(reported))
                    {
                        return Failure(ErrorMessages.Assistant.ProviderFailed);
                    }
                    if (AssistantOptions.ValidId(reported))
                    {
                        model = reported;
                    }
                    continue;
                case RawContentBlockStopEvent:
                    inTextBlock = false;
                    continue;
                case RawContentBlockStartEvent block when started:
                    if (!block.ContentBlock.TryPickText(out var content))
                    {
                        inTextBlock = false;
                        continue;
                    }
                    inTextBlock = true;
                    newBlock = text.Length > 0;
                    fragment = content.Text;
                    break;
                case RawContentBlockDeltaEvent part when inTextBlock && part.Delta.TryPickText(out var change):
                    fragment = change.Text;
                    break;
                case RawMessageDeltaEvent update:
                    outputTokens = update.Usage?.OutputTokens;
                    stopReason = update.Delta.StopReason is { } reason ? (string)reason : null;
                    if (stopReason == "refusal")
                    {
                        return Failure(ErrorMessages.Assistant.NoAnswer);
                    }
                    continue;
                case RawMessageStopEvent when started && stopReason is not null:
                    if (text.Length == 0)
                    {
                        logger.LogWarning("Assistant provider returned no text after {ElapsedMs} ms", Elapsed(startTime));
                        return Failure(ErrorMessages.Assistant.NoAnswer);
                    }

                    logger.LogInformation(
                        "Assistant provider answered in {ElapsedMs} ms ({StopReason}, {InputTokens} input and {OutputTokens} output tokens)",
                        Elapsed(startTime), SafeStopReason(stopReason), inputTokens, outputTokens);
                    if (text.Pending.Length > 0 && onText is not null)
                    {
                        await onText(text.Pending, token);
                    }

                    return Result<AssistantCompletion>.Success(new AssistantCompletion(text.ToString(), model)
                    {
                        Provider = connection.Provider
                    });
                case RawMessageStopEvent or RawMessageStartEvent:
                    return Failure(ErrorMessages.Assistant.ProviderFailed);
                default:
                    // Ignore pings, thinking, tool data and future non-text events.
                    continue;
            }

            if (string.IsNullOrEmpty(fragment))
            {
                continue;
            }

            if (newBlock)
            {
                fragment = "\n" + fragment;
                newBlock = false;
            }

            if (!text.TryAppend(fragment, out var delta))
            {
                return Failure(ErrorMessages.Assistant.ProviderFailed);
            }
            if (onText is not null && delta.Length > 0)
            {
                await onText(delta, token);
            }
        }

        // EOF without message_stop is a broken stream, never a successful partial answer.
        return Failure(ErrorMessages.Assistant.ProviderFailed);
    }

    // Never log arbitrary strings returned by a gateway, even in metadata fields.
    private static string SafeStopReason(string reason) => reason switch
    {
        "end_turn" or "max_tokens" or "stop_sequence" or "tool_use" or "pause_turn" or
            "model_context_window_exceeded" => reason,
        _ => "unknown"
    };

    private double Elapsed(long start) => timeProvider.GetElapsedTime(start).TotalMilliseconds;

    private static Result<AssistantCompletion> Failure(Error error) =>
        Result<AssistantCompletion>.Failure(error, ErrorType.DependencyFailed);
}
