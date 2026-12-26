using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Assistant.Services;
using MyProject.Shared;
using MsOptions = Microsoft.Extensions.Options.Options;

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
        new(new HttpClient(handler), MsOptions.Create(options ?? new AssistantOptions
        {
            Enabled = true,
            BaseUrl = "https://provider.test",
            ApiKey = ApiKey,
            Model = "claude-test",
            MaxOutputTokens = 2048,
            Effort = "low"
        }), _timeProvider, _logger);

    private static object Message(string stopReason, params object[] content) => new
    {
        id = "msg_1",
        type = "message",
        role = "assistant",
        model = "claude-test-20261201",
        stop_reason = stopReason,
        content,
        usage = new { input_tokens = 12, output_tokens = 34 }
    };

    [Fact]
    public async Task Complete_SendsAMessagesRequestWithTheKeyInAHeader()
    {
        var handler = new MockHttpMessageHandler().WithJsonResponse(Message("end_turn", new { type = "text", text = "Use the user menu." }));

        await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        var request = Assert.Single(handler.SentRequests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://provider.test/v1/messages", request.RequestUri?.ToString());
        Assert.Equal(ApiKey, request.Headers.GetValues("x-api-key").Single());
        Assert.Equal(AnthropicMessagesProvider.ApiVersion, request.Headers.GetValues("anthropic-version").Single());

        using var body = JsonDocument.Parse(handler.CapturedBodies[0] ?? "{}");
        var root = body.RootElement;
        Assert.Equal("claude-test", root.GetProperty("model").GetString());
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
        var handler = new MockHttpMessageHandler().WithJsonResponse(Message("end_turn", new { type = "text", text = "ok" }));

        await CreateSut(handler, new AssistantOptions { ApiKey = ApiKey, Model = "m", Effort = "" })
            .CompleteAsync(Prompt, CancellationToken.None);

        using var body = JsonDocument.Parse(handler.CapturedBodies[0] ?? "{}");
        Assert.False(body.RootElement.TryGetProperty("output_config", out _));
    }

    [Fact]
    public async Task Complete_ReturnsTheTextBlocksAndTheReportedModel()
    {
        var handler = new MockHttpMessageHandler().WithJsonResponse(Message("end_turn",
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
        var handler = new MockHttpMessageHandler().WithJsonResponse(Message("refusal", new { type = "text", text = "partial" }));

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.NoAnswer, result.Error);
        Assert.Equal(ErrorType.DependencyFailed, result.ErrorType);
    }

    [Fact]
    public async Task Complete_NoText_IsNoAnswer()
    {
        var handler = new MockHttpMessageHandler().WithJsonResponse(Message("max_tokens", new { type = "thinking", thinking = "" }));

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
            .WithJsonResponse(Message("end_turn", new { type = "text", text = "should not be reached" }));

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.ProviderFailed, result.Error);
        Assert.Equal(ErrorType.DependencyFailed, result.ErrorType);
        Assert.Single(handler.SentRequests);
        Assert.Contains(_logger.Entries, e => e.Message.Contains("overloaded_error"));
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
        var sut = CreateSut(handler, new AssistantOptions { ApiKey = ApiKey, Model = "m", Timeout = TimeSpan.FromSeconds(30) });

        var pending = sut.CompleteAsync(Prompt, CancellationToken.None);
        await entered.Task;
        _timeProvider.Advance(TimeSpan.FromSeconds(31));
        var result = await pending;

        Assert.Equal(ErrorMessages.Assistant.ProviderTimeout, result.Error);
        Assert.Equal(1, calls);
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
        var handler = new MockHttpMessageHandler().WithJsonResponse(Message("end_turn", new { type = "text", text = "Private answer" }));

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
}
