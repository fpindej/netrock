using System.Net.Http.Json;
using System.Net.ServerSentEvents;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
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
    IOptions<AssistantOptions> options,
    TimeProvider timeProvider,
    ILogger<AnthropicMessagesProvider> logger) : IAssistantProvider
{
    /// <summary>
    /// The Messages API version this adapter speaks, sent as the <c>anthropic-version</c> header.
    /// </summary>
    internal const string ApiVersion = "2026-10-21";

    /// <inheritdoc />
    public async Task<Result<AssistantCompletion>> CompleteAsync(
        AssistantPrompt prompt, CancellationToken cancellationToken,
        Func<string, CancellationToken, Task>? onText = null)
    {
        var settings = options.Value;
        using var timeout = new CancellationTokenSource(settings.Timeout, timeProvider);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeout.Token);
        using var request = CreateRequest(settings, prompt);
        var started = timeProvider.GetTimestamp();

        try
        {
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);

            if (!response.IsSuccessStatusCode)
            {
                var errorType = await ReadErrorTypeAsync(response, linked.Token);
                logger.LogWarning(
                    "Assistant provider returned HTTP {StatusCode} ({ErrorType}) after {ElapsedMs} ms",
                    (int)response.StatusCode, errorType, Elapsed(started));
                return Failure(ErrorMessages.Assistant.ProviderFailed);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(linked.Token);
            var result = await ReadStreamAsync(stream, settings.Model, onText, linked.Token);
            logger.LogInformation("Assistant provider stream finished after {ElapsedMs} ms", Elapsed(started));
            return result;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Assistant provider timed out after {ElapsedMs} ms", Elapsed(started));
            return Failure(ErrorMessages.Assistant.ProviderTimeout);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning("Assistant provider request failed ({HttpRequestError}, HTTP {StatusCode})",
                ex.HttpRequestError, (int?)ex.StatusCode);
            return Failure(ErrorMessages.Assistant.ProviderFailed);
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            logger.LogWarning("Assistant provider returned a body that is not a Messages API response");
            return Failure(ErrorMessages.Assistant.ProviderFailed);
        }
    }

    private static HttpRequestMessage CreateRequest(AssistantOptions settings, AssistantPrompt prompt)
    {
        var baseUrl = settings.BaseUrl.EndsWith('/') ? settings.BaseUrl : settings.BaseUrl + "/";
        var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(baseUrl), "v1/messages"))
        {
            Content = JsonContent.Create(new MessagesRequest
            {
                Model = settings.Model,
                Stream = true,
                MaxTokens = settings.MaxOutputTokens,
                System = prompt.SystemPrompt,
                Messages = [new MessageParam { Role = "user", Content = prompt.UserMessage }],
                OutputConfig = settings.Effort.Length > 0 ? new OutputConfig { Effort = settings.Effort } : null
            })
        };

        request.Headers.Add("x-api-key", settings.ApiKey);
        request.Headers.Add("anthropic-version", ApiVersion);
        return request;
    }

    private static async Task<Result<AssistantCompletion>> ReadStreamAsync(
        Stream stream, string model, Func<string, CancellationToken, Task>? onText, CancellationToken token)
    {
        var text = new StringBuilder();
        var started = false;
        var newBlock = false;
        var inTextBlock = false;
        string? stopReason = null;

        await foreach (var item in SseParser.Create(stream).EnumerateAsync(token))
        {
            token.ThrowIfCancellationRequested();
            var frame = JsonSerializer.Deserialize<Frame>(item.Data);
            string? fragment;
            switch (frame?.Type)
            {
                case "message_start" when !started:
                    started = true;
                    if (!string.IsNullOrWhiteSpace(frame.Message?.Model))
                    {
                        model = frame.Message.Model;
                    }
                    continue;
                case "content_block_stop":
                    inTextBlock = false;
                    continue;
                case "content_block_start" when started:
                    inTextBlock = frame.ContentBlock?.Type == "text";
                    if (!inTextBlock)
                    {
                        continue;
                    }

                    newBlock = text.Length > 0;
                    fragment = frame.ContentBlock!.Text;
                    break;
                case "content_block_delta" when inTextBlock && frame.Delta?.Type == "text_delta":
                    fragment = frame.Delta.Text;
                    break;
                case "message_delta":
                    stopReason = frame.Delta?.StopReason;
                    if (stopReason == "refusal")
                    {
                        return Failure(ErrorMessages.Assistant.NoAnswer);
                    }
                    continue;
                case "message_stop" when started && stopReason is not null:
                    return text.Length == 0
                        ? Failure(ErrorMessages.Assistant.NoAnswer)
                        : Result<AssistantCompletion>.Success(new AssistantCompletion(text.ToString(), model));
                case null or "error" or "message_stop" or "message_start":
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

            text.Append(fragment);
            if (onText is not null)
            {
                await onText(fragment, token);
            }
        }

        // EOF without message_stop is a broken stream, never a successful partial answer.
        return Failure(ErrorMessages.Assistant.ProviderFailed);
    }

    /// <summary>
    /// Reads only the error <c>type</c> of a provider error body for the log; the message is never logged
    /// because it can echo request details.
    /// </summary>
    private static async Task<string> ReadErrorTypeAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            var body = await response.Content.ReadFromJsonAsync<ErrorResponse>(cancellationToken);
            return body?.Error?.Type ?? "unknown";
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or HttpRequestException)
        {
            return "unknown";
        }
    }

    private long Elapsed(long started) => (long)timeProvider.GetElapsedTime(started).TotalMilliseconds;

    private static Result<AssistantCompletion> Failure(Error error) =>
        Result<AssistantCompletion>.Failure(error, ErrorType.DependencyFailed);

    private sealed class MessagesRequest
    {
        [JsonPropertyName("model")]
        public required string Model { get; init; }

        [JsonPropertyName("stream")]
        public required bool Stream { get; init; }

        [JsonPropertyName("max_tokens")]
        public required int MaxTokens { get; init; }

        [JsonPropertyName("system")]
        public required string System { get; init; }

        [JsonPropertyName("messages")]
        public required IReadOnlyList<MessageParam> Messages { get; init; }

        [JsonPropertyName("output_config")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public OutputConfig? OutputConfig { get; init; }
    }

    private sealed class MessageParam
    {
        [JsonPropertyName("role")]
        public required string Role { get; init; }

        [JsonPropertyName("content")]
        public required string Content { get; init; }
    }

    private sealed class OutputConfig
    {
        [JsonPropertyName("effort")]
        public required string Effort { get; init; }
    }

    private sealed record Frame(
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("message")] MessageStart? Message,
        [property: JsonPropertyName("content_block")] Block? ContentBlock,
        [property: JsonPropertyName("delta")] Block? Delta);

    private sealed record MessageStart([property: JsonPropertyName("model")] string? Model);

    private sealed record Block(
        [property: JsonPropertyName("type")] string? Type,
        [property: JsonPropertyName("text")] string? Text,
        [property: JsonPropertyName("stop_reason")] string? StopReason);

    private sealed class ErrorResponse
    {
        [JsonPropertyName("error")]
        public ErrorDetail? Error { get; init; }
    }

    private sealed class ErrorDetail
    {
        [JsonPropertyName("type")]
        public string? Type { get; init; }
    }
}
