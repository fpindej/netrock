using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Assistant.Services;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services.Assistant;

/// <summary>
/// Exercises the Messages API adapter against a stub handler: no request ever leaves the process.
/// </summary>
public class AnthropicMessagesProviderTests
{
    private const string ApiKey = "sk-test-never-logged";

    private static readonly AssistantPrompt Prompt = new("System instructions", "Locale: en\nQuestion:\nHow do I sign out?");

    private readonly FakeTimeProvider _timeProvider = new();
    private readonly CapturingLogger<AnthropicMessagesProvider> _logger = new();

    private AnthropicMessagesProvider CreateSut(HttpMessageHandler handler, AssistantOptions? options = null) =>
        new(new HttpClient(new ProviderResponseLimitHandler { InnerHandler = handler }), new AssistantConnection
        {
            Settings = options ?? new AssistantOptions
            {
                Enabled = true,
                BaseUrl = "https://provider.test",
                ApiKey = ApiKey,
                Model = "claude-test",
                MaxOutputTokens = 2048,
                Effort = "low"
            }
        }, _timeProvider, _logger);

    private static string Event(object data) => $"event: {JsonSerializer.SerializeToElement(data).GetProperty("type").GetString()}\ndata: {JsonSerializer.Serialize(data)}\n\n";

    private static StringContent Message(string stopReason, params object[] content)
    {
        var events = Event(new { type = "message_start", message = new { model = "claude-test-20261201", usage = new { input_tokens = 10 } } });
        foreach (var block in content)
        {
            events += Event(new { type = "content_block_start", content_block = block });
        }

        events += Event(new { type = "message_delta", delta = new { stop_reason = stopReason }, usage = new { output_tokens = 5 } });
        events += Event(new { type = "message_stop" });
        return new StringContent(events, System.Text.Encoding.UTF8, "text/event-stream");
    }

    private static string PartialStream() =>
        Event(new { type = "message_start", message = new { model = "reported", usage = new { input_tokens = 42 } } }) +
        Event(new { type = "ping" }) +
        Event(new { type = "content_block_delta", delta = new { type = "thinking_delta", thinking = "hidden" } }) +
        Event(new { type = "content_block_start", content_block = new { type = "text", text = "" } }) +
        Event(new { type = "content_block_delta", delta = new { type = "text_delta", text = "Část" } });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Complete_EchoedCredential_NeverDelivered(bool inModel)
    {
        var events = PartialStream().Replace("reported", inModel ? ApiKey : "reported", StringComparison.Ordinal);
        foreach (var part in new[] { ApiKey[..6], ApiKey[6..] })
        {
            events += Event(new { type = "content_block_delta", delta = new { type = "text_delta", text = part } });
        }

        events += Event(new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = 5 } });
        events += Event(new { type = "message_stop" });
        var handler = new MockHttpMessageHandler().WithContent(new StringContent(events));
        var delivered = string.Empty;

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None, (delta, _) =>
        {
            delivered += delta;
            return Task.CompletedTask;
        });

        Assert.Equal(ErrorMessages.Assistant.ProviderFailed, result.Error);
        Assert.Equal(inModel ? string.Empty : "Část", delivered);
    }

    [Theory]
    [InlineData("max_tokens")]
    [InlineData("end_turn")]
    public async Task Complete_TruncatedKeyEcho_IsRejectedBeforeDelivery(string reason)
    {
        var capped = reason == "end_turn";
        var padding = capped ? new string('a', AssistantAnswerSanitizer.MaxAnswerLength - "Část".Length - ApiKey.Length + 1) : "";
        var events = PartialStream();
        foreach (var part in new[] { padding + ApiKey[..6], capped ? ApiKey[6..] : ApiKey[6..^1] })
        {
            events += Event(new { type = "content_block_delta", delta = new { type = "text_delta", text = part } });
        }

        events += Event(new { type = "message_delta", delta = new { stop_reason = reason }, usage = new { output_tokens = 5 } });
        events += Event(new { type = "message_stop" });
        var handler = new MockHttpMessageHandler().WithContent(new StringContent(events));
        var delivered = string.Empty;

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None, (delta, _) =>
        {
            delivered += delta;
            return Task.CompletedTask;
        });

        Assert.Equal(ErrorMessages.Assistant.ProviderFailed, result.Error);
        Assert.Equal("Část" + padding, delivered);
    }

    [Fact]
    public async Task Complete_InvalidModelLabel_UsesConfiguredModel()
    {
        var events = PartialStream().Replace("reported", new string('x', 129), StringComparison.Ordinal)
            + Event(new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = 5 } })
            + Event(new { type = "message_stop" });
        var handler = new MockHttpMessageHandler().WithContent(new StringContent(events));

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.Equal("claude-test", result.Value!.Model);
    }

    [Fact]
    public async Task Complete_OversizedLine_StopsBeforeParsing()
    {
        var line = "data: " + new string(' ', ProviderResponseStream.MaxBytes) + "{\"type\":\"ping\"}\n\n";
        var handler = new MockHttpMessageHandler().WithContent(new StringContent(line + PartialStream()));

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None,
            (_, _) => throw new InvalidOperationException("Text after the limit must not be delivered"));

        Assert.Equal(ErrorMessages.Assistant.ProviderFailed, result.Error);
        Assert.Contains(_logger.Entries, e => e.Message.Contains("unreadable"));
    }

    [Fact]
    public async Task Complete_BoundsAccumulatedText()
    {
        var handler = new MockHttpMessageHandler().WithContent(
            Message("end_turn", new { type = "text", text = new string('x', 50000) }));

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.Equal(AssistantAnswerSanitizer.MaxAnswerLength, result.Value.Text.Length);
    }

    [Fact]
    public async Task Complete_ClientWriteFailure_PropagatesWithoutProviderError()
    {
        var handler = new MockHttpMessageHandler().WithContent(new StringContent(PartialStream()));
        var failure = new IOException("client disconnected");

        var thrown = await Assert.ThrowsAsync<IOException>(() =>
            CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None, (_, _) => throw failure));

        Assert.Same(failure, thrown);
        Assert.Empty(_logger.Entries);
    }

    [Theory]
    [InlineData("overloaded_error")]
    [InlineData(ApiKey)]
    public async Task Complete_StreamError_DoesNotLogPayloads(string type)
    {
        var events = PartialStream() + Event(new { type = "error", error = new { type, message = ApiKey } });
        var handler = new MockHttpMessageHandler().WithContent(new StringContent(events));

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.ProviderFailed, result.Error);
        Assert.NotEmpty(_logger.Entries);
        Assert.DoesNotContain(_logger.Entries, e => e.Message.Contains(ApiKey) || e.Message.Contains("Část"));
    }

    [Fact]
    public async Task Complete_ForwardsOnlyTextAndConfirmsReportedModel()
    {
        var events = PartialStream() +
            Event(new { type = "content_block_delta", delta = new { type = "text_delta", text = " dvě" } }) +
            Event(new { type = "content_block_stop" }) +
            Event(new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = 17 } }) +
            Event(new { type = "message_stop" });
        var handler = new MockHttpMessageHandler().WithContent(new StringContent(events));
        var received = new List<string>();

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None, (delta, _) =>
        {
            received.Add(delta);
            return Task.CompletedTask;
        });

        Assert.Equal(["Část", " dvě"], received);
        Assert.Equal(new AssistantCompletion("Část dvě", "reported"), result.Value);
        Assert.Contains(_logger.Entries, e => e.Message.Contains("end_turn, 42 input and 17 output tokens"));
    }

    [Fact]
    public async Task Complete_StreamsBeforeEofAndCancelsDuringRead()
    {
        var pipe = new System.IO.Pipelines.Pipe();
        // Make the first event immediately readable, then keep the writer open so the next
        // read must wait for cancellation. No worker scheduling is needed to publish the event.
        await pipe.Writer.WriteAsync(System.Text.Encoding.UTF8.GetBytes(PartialStream()));
        var handler = new MockHttpMessageHandler().WithContent(new StreamContent(pipe.Reader.AsStream()));
        using var caller = new CancellationTokenSource();
        var first = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = CreateSut(handler).CompleteAsync(Prompt, caller.Token, (delta, _) =>
        {
            first.SetResult(delta);
            return Task.CompletedTask;
        });

        Assert.Equal("Část", await first.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(pending.IsCompleted);
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await pipe.Writer.CompleteAsync();
        Assert.Single(handler.SentRequests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("data: {bad}\n\n")]
    [InlineData("data: {\"type\":\"error\"}\n\n")]
    public async Task Complete_InterruptedStream_DoesNotCommitPartialAnswerOrRetry(string ending)
    {
        var handler = new MockHttpMessageHandler().WithContent(new StringContent(PartialStream() + ending));

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.ProviderFailed, result.Error);
        Assert.Single(handler.SentRequests);
    }

    [Fact]
    public async Task Complete_SendsAMessagesRequestWithTheKeyInAHeader()
    {
        var handler = new MockHttpMessageHandler().WithContent(Message("end_turn", new { type = "text", text = "Use the user menu." }));

        await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        var request = Assert.Single(handler.SentRequests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://provider.test/v1/messages", request.RequestUri?.ToString());
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal(ApiKey, request.Headers.Authorization?.Parameter);
        Assert.False(string.IsNullOrEmpty(request.Headers.GetValues("anthropic-version").Single()));

        using var body = JsonDocument.Parse(handler.CapturedBodies[0] ?? "{}");
        var root = body.RootElement;
        Assert.Equal("claude-test", root.GetProperty("model").GetString());
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.Equal(2048, root.GetProperty("max_tokens").GetInt32());
        Assert.Equal("System instructions", root.GetProperty("system").GetString());
        Assert.Equal("low", root.GetProperty("output_config").GetProperty("effort").GetString());
        var message = Assert.Single(root.GetProperty("messages").EnumerateArray().ToList());
        Assert.Equal("user", message.GetProperty("role").GetString());
        Assert.Equal(Prompt.UserMessage, message.GetProperty("content").GetString());
        Assert.DoesNotContain(ApiKey, handler.CapturedBodies[0]);
        Assert.False(root.TryGetProperty("temperature", out _));
    }

    [Fact]
    public async Task Complete_EmptyEffort_OmitsOutputConfig()
    {
        var handler = new MockHttpMessageHandler().WithContent(Message("end_turn", new { type = "text", text = "ok" }));

        await CreateSut(handler, new AssistantOptions { Enabled = true, ApiKey = ApiKey, Model = "m", Effort = "" })
            .CompleteAsync(Prompt, CancellationToken.None);

        using var body = JsonDocument.Parse(handler.CapturedBodies[0] ?? "{}");
        Assert.False(body.RootElement.TryGetProperty("output_config", out _));
    }

    [Fact]
    public async Task Complete_ReturnsTheTextBlocksAndTheReportedModel()
    {
        var handler = new MockHttpMessageHandler().WithContent(Message("end_turn",
            new { type = "thinking", thinking = "" },
            new { type = "text", text = "First." },
            new { type = "text", text = "Second." }));

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("First.\nSecond.", result.Value.Text);
        Assert.Equal("claude-test-20261201", result.Value.Model);
    }

    [Fact]
    public async Task Complete_Refusal_IsNoAnswer()
    {
        var handler = new MockHttpMessageHandler().WithContent(Message("refusal", new { type = "text", text = "partial" }));

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.NoAnswer, result.Error);
        Assert.Equal(ErrorType.DependencyFailed, result.ErrorType);
    }

    [Fact]
    public async Task Complete_NoText_IsNoAnswer()
    {
        var handler = new MockHttpMessageHandler().WithContent(Message("max_tokens", new { type = "thinking", thinking = "" }));

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.NoAnswer, result.Error);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    [InlineData(HttpStatusCode.InternalServerError)]
    [InlineData((HttpStatusCode)529)]
    public async Task Complete_ProviderError_FailsOnceWithoutRetrying(HttpStatusCode status)
    {
        var handler = new MockHttpMessageHandler()
            .WithJsonResponse(new { type = "error", error = new { type = "overloaded_error", message = "echo " + ApiKey } }, status)
            .WithContent(Message("end_turn", new { type = "text", text = "should not be reached" }));

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.ProviderFailed, result.Error);
        Assert.Equal(ErrorType.DependencyFailed, result.ErrorType);
        Assert.Single(handler.SentRequests);
        Assert.Contains(_logger.Entries, e => e.Message.Contains($"HTTP {(int)status}"));
        Assert.DoesNotContain(_logger.Entries, e => e.Message.Contains(ApiKey));
    }

    [Fact]
    public async Task Complete_BodyIsNotJson_IsProviderFailed()
    {
        var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html>gateway</html>", System.Text.Encoding.UTF8, "application/json")
        }));

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.ProviderFailed, result.Error);
    }

    [Fact]
    public async Task Complete_NetworkFailure_IsProviderFailed()
    {
        var handler = new StubHandler((_, _) => throw new HttpRequestException(HttpRequestError.ConnectionError));

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.ProviderFailed, result.Error);
    }

    [Fact]
    public async Task Complete_ProviderSlowerThanTheTimeout_IsProviderTimeout()
    {
        var entered = new TaskCompletionSource();
        var calls = 0;
        var handler = new StubHandler(async (_, ct) =>
        {
            Interlocked.Increment(ref calls);
            entered.SetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });
        var sut = CreateSut(handler, new AssistantOptions { Enabled = true, ApiKey = ApiKey, Model = "m", Timeout = TimeSpan.FromSeconds(30) });

        var pending = sut.CompleteAsync(Prompt, CancellationToken.None);
        await entered.Task;
        _timeProvider.Advance(TimeSpan.FromSeconds(31));
        var result = await pending;

        Assert.Equal(ErrorMessages.Assistant.ProviderTimeout, result.Error);
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Complete_TimeoutWhileDeliveringText_ReportsProviderTimeout()
    {
        var handler = new MockHttpMessageHandler().WithContent(Message("end_turn", new { type = "text", text = "answer" }));
        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None, (_, ct) =>
        {
            _timeProvider.Advance(TimeSpan.FromMinutes(3));
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        });
        Assert.Equal(ErrorMessages.Assistant.ProviderTimeout, result.Error);
    }

    [Fact]
    public async Task Complete_CallerCancels_PropagatesTheCancellation()
    {
        using var caller = new CancellationTokenSource();
        var handler = new StubHandler(async (_, ct) =>
        {
            await caller.CancelAsync();
            await Task.Delay(Timeout.Infinite, ct);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateSut(handler).CompleteAsync(Prompt, caller.Token));
    }

    [Fact]
    public async Task Complete_NeverLogsThePromptOrAnswer()
    {
        var handler = new MockHttpMessageHandler().WithContent(Message("end_turn", new { type = "text", text = "Private answer" }));

        await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.NotEmpty(_logger.Entries);
        Assert.DoesNotContain(_logger.Entries, e =>
            e.Message.Contains("sign out") || e.Message.Contains("Private answer") || e.Message.Contains(ApiKey));
    }

    private sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request, cancellationToken);
    }

    [Fact]
    public async Task Complete_EchoedCredentialIsNeverReturnedOrLogged()
    {
        var handler = new MockHttpMessageHandler().WithJsonResponse(Message(ApiKey, new { type = "text", text = ApiKey }));
        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);
        Assert.Equal(ErrorMessages.Assistant.ProviderFailed, result.Error);
        Assert.DoesNotContain(_logger.Entries, entry => entry.Message.Contains(ApiKey));
    }
}
