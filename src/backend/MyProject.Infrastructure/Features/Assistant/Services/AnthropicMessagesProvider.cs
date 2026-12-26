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
    /// <summary>
    /// The Messages API version this adapter speaks, sent as the <c>anthropic-version</c> header.
    /// </summary>
    internal const string ApiVersion = "2026-10-21";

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
        using var request = CreateRequest(settings, prompt);
        var started = timeProvider.GetTimestamp();
        var delivering = false;

        // A downstream write failure must escape the provider's transport error handlers.
        async Task DeliverAsync(string fragment, CancellationToken token)
        {
            delivering = true;
            await onText!(fragment, token);
            delivering = false;
        }

        try
        {
            using var response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, linked.Token);

            await using var stream = new ProviderResponseStream(await response.Content.ReadAsStreamAsync(linked.Token));
            if (!response.IsSuccessStatusCode)
            {
                var errorType = await ReadErrorTypeAsync(stream, linked.Token);
                logger.LogWarning(
                    "Assistant provider returned HTTP {StatusCode} ({ErrorType}) after {ElapsedMs} ms",
                    (int)response.StatusCode, errorType, Elapsed(started));
                return Failure(ErrorMessages.Assistant.ProviderFailed);
            }

            return await ReadStreamAsync(stream, settings, onText is null ? null : DeliverAsync, started, linked.Token);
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
        catch (HttpRequestException ex) when (!delivering)
        {
            logger.LogWarning("Assistant provider request failed ({HttpRequestError}, HTTP {StatusCode})",
                ex.HttpRequestError, (int?)ex.StatusCode);
            return Failure(ErrorMessages.Assistant.ProviderFailed);
        }
        catch (Exception ex) when (!delivering && ex is (JsonException or IOException))
        {
            logger.LogWarning("Assistant provider stream was unreadable or invalid");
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

    private async Task<Result<AssistantCompletion>> ReadStreamAsync(
        Stream stream, AssistantOptions settings, Func<string, CancellationToken, Task>? onText, long startTime,
        CancellationToken token)
    {
        var model = settings.Model;
        // Reject a recognizable prefix before a token or answer limit can truncate an echo.
        var keyPrefix = settings.ApiKey[..Math.Min(8, settings.ApiKey.Length)];
        var pending = string.Empty;
        var text = new AssistantAnswerSanitizer();
        int? inputTokens = null;
        int? outputTokens = null;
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
                    inputTokens = frame.Message?.Usage?.InputTokens;
                    if (!string.IsNullOrWhiteSpace(frame.Message?.Model))
                    {
                        if (frame.Message.Model.Contains(keyPrefix, StringComparison.Ordinal))
                        {
                            return Failure(ErrorMessages.Assistant.ProviderFailed);
                        }

                        if (AssistantOptions.ValidId(frame.Message.Model))
                        {
                            model = frame.Message.Model;
                        }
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
                    outputTokens = frame.Usage?.OutputTokens;
                    stopReason = frame.Delta?.StopReason;
                    if (stopReason == "refusal")
                    {
                        logger.LogInformation("Assistant provider refused the question after {ElapsedMs} ms", Elapsed(startTime));
                        return Failure(ErrorMessages.Assistant.NoAnswer);
                    }
                    continue;
                case "message_stop" when started && stopReason is not null:
                    if (text.Length == 0)
                    {
                        logger.LogWarning("Assistant provider returned no text after {ElapsedMs} ms", Elapsed(startTime));
                        return Failure(ErrorMessages.Assistant.NoAnswer);
                    }

                    logger.LogInformation(
                        "Assistant provider answered in {ElapsedMs} ms ({StopReason}, {InputTokens} input and {OutputTokens} output tokens)",
                        Elapsed(startTime), SafeStopReason(stopReason), inputTokens, outputTokens);
                    if (pending.Length > 0 && onText is not null)
                    {
                        await onText(pending, token);
                    }

                    return Result<AssistantCompletion>.Success(new AssistantCompletion(text.ToString(), model)
                    {
                        Provider = connection.Provider
                    });
                case "error":
                    logger.LogWarning("Assistant provider stream failed ({ErrorType}) after {ElapsedMs} ms",
                        SafeErrorType(frame.Error?.Type), Elapsed(startTime));
                    return Failure(ErrorMessages.Assistant.ProviderFailed);
                case null or "message_stop" or "message_start":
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

            // Withhold any possible prefix of an echoed key, even across SSE events.
            var delta = text.Append(fragment);
            if (delta.Length == 0)
            {
                continue;
            }

            var candidate = pending + delta;
            if (candidate.Contains(keyPrefix, StringComparison.Ordinal))
            {
                return Failure(ErrorMessages.Assistant.ProviderFailed);
            }

            var overlap = Math.Min(candidate.Length, keyPrefix.Length - 1);
            while (overlap > 0 && !candidate.AsSpan().EndsWith(keyPrefix.AsSpan(0, overlap), StringComparison.Ordinal))
            {
                overlap--;
            }

            pending = candidate[^overlap..];
            if (onText is not null && candidate.Length > overlap)
            {
                await onText(candidate[..^overlap], token);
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

    private static string SafeErrorType(string? type) => type switch
    {
        "invalid_request_error" or "authentication_error" or "permission_error" or "not_found_error" or
            "request_too_large" or "rate_limit_error" or "api_error" or "overloaded_error" or
            "billing_error" or "timeout_error" => type,
        _ => "unknown"
    };

    private static async Task<string> ReadErrorTypeAsync(Stream stream, CancellationToken cancellationToken)
    {
        try
        {
            var body = await JsonSerializer.DeserializeAsync<ErrorResponse>(stream, cancellationToken: cancellationToken);
            return SafeErrorType(body?.Error?.Type);
        }
        catch (JsonException)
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
        [property: JsonPropertyName("delta")] Block? Delta,
        [property: JsonPropertyName("usage")] Usage? Usage,
        [property: JsonPropertyName("error")] ErrorDetail? Error);

    private sealed record MessageStart(
        [property: JsonPropertyName("model")] string? Model,
        [property: JsonPropertyName("usage")] Usage? Usage);

    private sealed record Usage(
        [property: JsonPropertyName("input_tokens")] int? InputTokens,
        [property: JsonPropertyName("output_tokens")] int? OutputTokens);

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
