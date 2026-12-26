using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Shared;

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
        using var request = CreateRequest(settings, prompt);
        var delivering = false;

        // A client disconnect must escape the upstream transport error handlers.
        async Task DeliverAsync(string fragment, CancellationToken token)
        {
            delivering = true;
            await onText!(fragment, token);
            delivering = false;
        }

        try
        {
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);
            if (!response.IsSuccessStatusCode)
            {
                // Error bodies and reason phrases can contain arbitrary upstream data.
                logger.LogWarning("Assistant chat provider returned HTTP {StatusCode}", (int)response.StatusCode);
                return Failure(ErrorMessages.Assistant.ProviderFailed);
            }

            await using var stream = new ProviderResponseStream(await response.Content.ReadAsStreamAsync(linked.Token));
            return await ReadStreamAsync(stream, settings, onText is null ? null : DeliverAsync, linked.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && timeout.IsCancellationRequested)
        {
            logger.LogWarning("Assistant chat provider timed out");
            return Failure(ErrorMessages.Assistant.ProviderTimeout);
        }
        catch (Exception ex) when (!delivering && ex is (HttpRequestException or JsonException or IOException))
        {
            logger.LogWarning("Assistant chat provider request failed or stream was invalid");
            return Failure(ErrorMessages.Assistant.ProviderFailed);
        }
    }

    private static HttpRequestMessage CreateRequest(AssistantOptions settings, AssistantPrompt prompt)
    {
        var messages = new List<Message> { new("system", prompt.SystemPrompt) };
        foreach (var turn in prompt.History)
        {
            messages.Add(new Message("user", turn.Question));
            messages.Add(new Message("assistant", turn.Answer));
        }

        messages.Add(new Message("user", prompt.UserMessage));
        var endpoint = settings.BaseUrl.TrimEnd('/') + "/v1/chat/completions";
        var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
        {
            Content = JsonContent.Create(new
            {
                model = settings.Model,
                messages,
                max_completion_tokens = settings.MaxOutputTokens,
                stream = true,
                store = false
            })
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", settings.ApiKey);
        return request;
    }

    private async Task<Result<AssistantCompletion>> ReadStreamAsync(
        Stream stream, AssistantOptions settings, Func<string, CancellationToken, Task>? onText, CancellationToken token)
    {
        var text = new ProviderAnswerBuffer(settings.ApiKey);
        var model = settings.Model;
        var finished = false;

        await foreach (var item in SseParser.Create(stream).EnumerateAsync(token))
        {
            token.ThrowIfCancellationRequested();
            if (item.Data == "[DONE]")
            {
                if (!finished)
                {
                    return Failure(ErrorMessages.Assistant.ProviderFailed);
                }

                if (text.Length == 0)
                {
                    return Failure(ErrorMessages.Assistant.NoAnswer);
                }

                if (onText is not null && text.Pending.Length > 0)
                {
                    await onText(text.Pending, token);
                }

                return Result<AssistantCompletion>.Success(new AssistantCompletion(text.ToString(), model)
                {
                    Provider = connection.Provider
                });
            }

            var frame = JsonSerializer.Deserialize<Chunk>(item.Data);
            if (frame is not { Error: null, Choices: not null })
            {
                return Failure(ErrorMessages.Assistant.ProviderFailed);
            }

            // Usage-only chunks carry an empty choices array.
            if (frame.Choices.Length == 0)
            {
                continue;
            }

            if (finished || frame.Choices is not [{ Index: 0, Delta: { } delta } choice])
            {
                return Failure(ErrorMessages.Assistant.ProviderFailed);
            }

            if (frame.Model is { } reported)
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

            if (!string.IsNullOrEmpty(delta.Refusal) || choice.FinishReason is "content_filter" or "tool_calls" or "function_call")
            {
                return Failure(ErrorMessages.Assistant.NoAnswer);
            }

            if (choice.FinishReason is not (null or "stop" or "length"))
            {
                return Failure(ErrorMessages.Assistant.ProviderFailed);
            }

            finished = choice.FinishReason is not null;
            if (string.IsNullOrEmpty(delta.Content))
            {
                continue;
            }

            if (!text.TryAppend(delta.Content, out var fragment))
            {
                return Failure(ErrorMessages.Assistant.ProviderFailed);
            }

            if (onText is not null && fragment.Length > 0)
            {
                await onText(fragment, token);
            }
        }

        return Failure(ErrorMessages.Assistant.ProviderFailed);
    }

    private static Result<AssistantCompletion> Failure(Error error) =>
        Result<AssistantCompletion>.Failure(error, ErrorType.DependencyFailed);

    private sealed record Message(string Role, string Content);

    private sealed record Chunk(
        [property: JsonPropertyName("model")] string? Model,
        [property: JsonPropertyName("choices")] Choice[]? Choices,
        [property: JsonPropertyName("error")] JsonElement? Error);

    private sealed record Choice(
        [property: JsonPropertyName("index")] int? Index,
        [property: JsonPropertyName("delta")] Delta? Delta,
        [property: JsonPropertyName("finish_reason")] string? FinishReason);

    private sealed record Delta(
        [property: JsonPropertyName("content")] string? Content,
        [property: JsonPropertyName("refusal")] string? Refusal);
}
