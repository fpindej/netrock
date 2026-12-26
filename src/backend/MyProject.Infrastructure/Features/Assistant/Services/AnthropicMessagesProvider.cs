using System.Net.Http.Json;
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
        AssistantPrompt prompt, CancellationToken cancellationToken)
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

            var body = await response.Content.ReadFromJsonAsync<MessagesResponse>(linked.Token);

            if (body is null)
            {
                logger.LogWarning("Assistant provider returned an empty body");
                return Failure(ErrorMessages.Assistant.ProviderFailed);
            }

            if (body.StopReason is "refusal")
            {
                logger.LogInformation("Assistant provider declined the question after {ElapsedMs} ms", Elapsed(started));
                return Failure(ErrorMessages.Assistant.NoAnswer);
            }

            var text = JoinText(body.Content);

            if (text.Length == 0)
            {
                logger.LogWarning("Assistant provider returned no text (stop reason {StopReason})", body.StopReason);
                return Failure(ErrorMessages.Assistant.NoAnswer);
            }

            logger.LogInformation(
                "Assistant provider answered in {ElapsedMs} ms (stop reason {StopReason}, {InputTokens} input and {OutputTokens} output tokens)",
                Elapsed(started), body.StopReason, body.Usage?.InputTokens, body.Usage?.OutputTokens);

            return Result<AssistantCompletion>.Success(new AssistantCompletion(
                text, string.IsNullOrWhiteSpace(body.Model) ? settings.Model : body.Model));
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
        catch (JsonException)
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

    private static string JoinText(IReadOnlyList<ContentBlock>? content)
    {
        if (content is null)
        {
            return string.Empty;
        }

        var builder = new StringBuilder();

        foreach (var block in content)
        {
            if (block is { Type: "text", Text: { Length: > 0 } text })
            {
                if (builder.Length > 0)
                {
                    builder.Append('\n');
                }

                builder.Append(text);
            }
        }

        return builder.ToString();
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

    private sealed class MessagesResponse
    {
        [JsonPropertyName("model")]
        public string? Model { get; init; }

        [JsonPropertyName("stop_reason")]
        public string? StopReason { get; init; }

        [JsonPropertyName("content")]
        public IReadOnlyList<ContentBlock>? Content { get; init; }

        [JsonPropertyName("usage")]
        public Usage? Usage { get; init; }
    }

    private sealed class ContentBlock
    {
        [JsonPropertyName("type")]
        public string? Type { get; init; }

        [JsonPropertyName("text")]
        public string? Text { get; init; }
    }

    private sealed class Usage
    {
        [JsonPropertyName("input_tokens")]
        public int? InputTokens { get; init; }

        [JsonPropertyName("output_tokens")]
        public int? OutputTokens { get; init; }
    }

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
