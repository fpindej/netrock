using System.ClientModel;
using System.ClientModel.Primitives;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Shared;
using OpenAI;
using OpenAI.Chat;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>
/// Streams a single text answer from an approved OpenAI-compatible Chat Completions endpoint.
/// An interrupted, refused or non-text completion never commits the provisional deltas.
/// </summary>
internal sealed class OpenAiChatProvider(
    HttpClient httpClient,
    AssistantConnection connection,
    TimeProvider timeProvider,
    ILogger<OpenAiChatProvider> logger) : IAssistantProvider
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

        connection.Settings = null;
        using var timeout = new CancellationTokenSource(settings.Timeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        var token = linked.Token;
        var delivering = false;

        // A client disconnect must escape the upstream error handlers.
        async Task DeliverAsync(string fragment)
        {
            if (onText is null || fragment.Length == 0)
            {
                return;
            }

            delivering = true;
            await onText(fragment, token);
            token.ThrowIfCancellationRequested();
            delivering = false;
        }

        try
        {
            var client = new ChatClient(settings.Model, new ApiKeyCredential(settings.ApiKey), new OpenAIClientOptions
            {
                Endpoint = new Uri(settings.BaseUrl.TrimEnd('/') + "/v1"),
                Transport = new HttpClientPipelineTransport(httpClient),
                RetryPolicy = new ClientRetryPolicy(0),
                NetworkTimeout = settings.Timeout,
                ClientLoggingOptions = new ClientLoggingOptions { EnableLogging = false },
                EnableDistributedTracing = false
            });
            var options = new ChatCompletionOptions
            {
                MaxOutputTokenCount = settings.MaxOutputTokens,
                StoredOutputEnabled = false
            };
            var text = new ProviderAnswerBuffer(settings.ApiKey);
            var model = settings.Model;
            var finished = false;

            await foreach (var update in client.CompleteChatStreamingAsync(Messages(prompt), options, token))
            {
                token.ThrowIfCancellationRequested();
                if (update is null || HasError(update))
                {
                    return Failure(ErrorMessages.Assistant.ProviderFailed);
                }

                if (update.Model is { } reported)
                {
                    if (text.ContainsKeyPrefix(reported))
                    {
                        return Failure(ErrorMessages.Assistant.ProviderFailed);
                    }

                    if (AssistantOptions.ValidId(reported))
                    {
                        model = reported;
                    }
                }

                if (!string.IsNullOrEmpty(update.RefusalUpdate) || update.ToolCallUpdates.Count > 0
                    || update.FinishReason is not (null or ChatFinishReason.Stop or ChatFinishReason.Length))
                {
                    return Failure(ErrorMessages.Assistant.NoAnswer);
                }

                // Usage-only updates can follow the final text event.
                if (finished && (update.FinishReason is not null || update.ContentUpdate.Count > 0))
                {
                    return Failure(ErrorMessages.Assistant.ProviderFailed);
                }

                finished |= update.FinishReason is not null;
                foreach (var part in update.ContentUpdate)
                {
                    if (part.Text is not string content || !text.TryAppend(content, out var delta))
                    {
                        return Failure(ErrorMessages.Assistant.ProviderFailed);
                    }

                    await DeliverAsync(delta);
                }
            }

            token.ThrowIfCancellationRequested();
            if (!finished)
            {
                return Failure(ErrorMessages.Assistant.ProviderFailed);
            }

            if (text.Length == 0)
            {
                return Failure(ErrorMessages.Assistant.NoAnswer);
            }

            await DeliverAsync(text.Pending);
            return Result<AssistantCompletion>.Success(new AssistantCompletion(text.ToString(), model)
            {
                Provider = connection.Provider
            });
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested
            && (!delivering || timeout.IsCancellationRequested))
        {
            logger.LogWarning("Assistant chat provider timed out");
            return Failure(ErrorMessages.Assistant.ProviderTimeout);
        }
        catch (ClientResultException ex) when (!delivering)
        {
            // SDK exceptions can contain raw response bodies and request details.
            logger.LogWarning("Assistant chat provider returned HTTP {StatusCode}", ex.Status);
            return Failure(ErrorMessages.Assistant.ProviderFailed);
        }
        catch (Exception ex) when (!delivering && ex is (HttpRequestException or JsonException
            or IOException or InvalidOperationException or FormatException or ArgumentException))
        {
            logger.LogWarning("Assistant chat provider request failed or stream was invalid");
            return Failure(ErrorMessages.Assistant.ProviderFailed);
        }
    }

    // The SDK exposes unmodeled SSE error envelopes through the raw update patch.
    // They can arrive after a finish reason, before the final [DONE] marker.
#pragma warning disable SCME0001
    private static bool HasError(StreamingChatCompletionUpdate update) => update.Patch.Contains("$.error"u8);
#pragma warning restore SCME0001

    private static IEnumerable<ChatMessage> Messages(AssistantPrompt prompt)
    {
        yield return new SystemChatMessage(prompt.SystemPrompt);
        foreach (var turn in prompt.History)
        {
            yield return new UserChatMessage(turn.Question);
            yield return new AssistantChatMessage(turn.Answer);
        }

        yield return new UserChatMessage(prompt.UserMessage);
    }

    private static Result<AssistantCompletion> Failure(Error error) =>
        Result<AssistantCompletion>.Failure(error, ErrorType.DependencyFailed);
}
