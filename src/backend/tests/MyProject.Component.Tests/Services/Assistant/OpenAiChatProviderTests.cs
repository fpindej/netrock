using System.IO.Pipelines;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Assistant.Services;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services.Assistant;

/// <summary>Exercises Chat Completions through an in-process handler with synthetic keys and SSE events.</summary>
public class OpenAiChatProviderTests
{
    private const string ApiKey = "sk-test-never-logged";
    private const string Done = "data: [DONE]\n\n";
    private static readonly AssistantPrompt Prompt = new("Product instructions", "Current question")
    {
        History = [new("Earlier question", "Earlier answer")]
    };

    private readonly FakeTimeProvider _clock = new();
    private readonly CapturingLogger<OpenAiChatProvider> _logger = new();

    private OpenAiChatProvider CreateSut(HttpMessageHandler handler) =>
        new(new HttpClient(new ProviderResponseLimitHandler(rejectEof: true) { InnerHandler = handler }), new AssistantConnection
        {
            Provider = "Gateway",
            Settings = new AssistantOptions
            {
                Enabled = true,
                BaseUrl = "https://provider.test/prefix/",
                ApiKey = ApiKey,
                Model = "configured",
                MaxOutputTokens = 512,
                Timeout = TimeSpan.FromSeconds(15)
            }
        }, _clock, _logger);

    private static string Event(object data) => $"data: {JsonSerializer.Serialize(data)}\n\n";

    private static string Chunk(string? content = null, string? finish = null, string? model = null) =>
        Event(new { model, choices = new[] { new { index = 0, delta = new { content }, finish_reason = finish } } });

    private static MockHttpMessageHandler Stream(string events) =>
        new MockHttpMessageHandler().WithContent(new StringContent(events, Encoding.UTF8, "text/event-stream"));

    [Fact]
    public async Task Complete_SendsApprovedRequestWithHistoryAndConsumesReservationOnce()
    {
        var handler = Stream(Chunk("Hello", "stop") + Done);
        var sut = CreateSut(handler);

        Assert.True((await sut.CompleteAsync(Prompt, CancellationToken.None)).IsSuccess);
        Assert.Equal(ErrorMessages.Assistant.NotAvailable, (await sut.CompleteAsync(Prompt, CancellationToken.None)).Error);

        var request = Assert.Single(handler.SentRequests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal(new Uri("https://provider.test/prefix/v1/chat/completions"), request.RequestUri);
        Assert.False(request.Headers.Contains("x-api-key"));
        Assert.False(request.Headers.Contains("anthropic-version"));
        Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
        Assert.Equal(ApiKey, request.Headers.Authorization?.Parameter);
        var body = Assert.Single(handler.CapturedBodies)!;
        Assert.DoesNotContain(ApiKey, body);
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal("configured", root.GetProperty("model").GetString());
        Assert.True(root.GetProperty("stream").GetBoolean());
        Assert.True(root.GetProperty("stream_options").GetProperty("include_usage").GetBoolean());
        Assert.False(root.GetProperty("store").GetBoolean());
        Assert.Equal(512, root.GetProperty("max_completion_tokens").GetInt32());
        var messages = root.GetProperty("messages").EnumerateArray().ToArray();
        Assert.Equal(["system", "user", "assistant", "user"], messages.Select(m => m.GetProperty("role").GetString()));
        Assert.Equal(["Product instructions", "Earlier question", "Earlier answer", "Current question"],
            messages.Select(m => m.GetProperty("content").GetString()));
    }

    [Theory]
    [InlineData("stop")]
    [InlineData("length")]
    public async Task Complete_DeliversSanitizedTextAndIgnoresMetadata(string finish)
    {
        var start = Event(new { choices = new[] { new { index = 0, delta = new { role = "assistant", reasoning = ApiKey } } } });
        var usage = Event(new { choices = Array.Empty<object>(), usage = new { total_tokens = 20 } });
        var handler = Stream(start + Chunk("  Část\0 ", model: "actual") + Chunk("dvě", finish) + usage + Done);
        var fragments = new List<string>();

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None, (delta, _) =>
        {
            fragments.Add(delta);
            return Task.CompletedTask;
        });

        Assert.Equal(["Část", " dvě"], fragments);
        Assert.Equal(new AssistantCompletion("Část dvě", "actual") { Provider = "Gateway" }, result.Value);
    }

    [Fact]
    public async Task Complete_BoundsTextAndRejectsUntrustedModelLabels()
    {
        var handler = Stream(Chunk(new string('a', 10000), "stop", "bad model\n") + Done);

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.Equal(AssistantAnswerSanitizer.MaxAnswerLength, result.Value!.Text.Length);
        Assert.Equal("configured", result.Value.Model);
    }

    [Theory]
    [InlineData("content_filter")]
    [InlineData("tool_calls")]
    [InlineData("function_call")]
    public async Task Complete_NonTextFinish_DiscardsPartialAnswer(string finish)
    {
        var handler = Stream(Chunk("Provisional") + Chunk(finish: finish) + Done);

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.NoAnswer, result.Error);
    }

    [Fact]
    public async Task Complete_Refusal_DiscardsAnswer()
    {
        var refused = Event(new { choices = new[] { new { index = 0, delta = new { refusal = "Refused" } } } });
        var handler = Stream(refused + Chunk("Do not display", "stop") + Done);

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.NoAnswer, result.Error);
    }

    [Theory]
    [InlineData("")]
    [InlineData(Done)]
    [InlineData("data: not json\n\n")]
    [InlineData("data: null\n\n")]
    [InlineData("data: {\"choices\":[null]}\n\n")]
    [InlineData("data: {\"error\":{\"message\":\"sk-test-never-logged\"}}\n\n")]
    [InlineData("data: {\"choices\":[{\"index\":1,\"delta\":{}}]}\n\n")]
    public async Task Complete_BrokenStream_NeverCommitsPartialText(string ending)
    {
        var handler = Stream(Chunk("Provisional") + ending);

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.ProviderFailed, result.Error);
        Assert.Single(handler.SentRequests);
        Assert.DoesNotContain(_logger.Entries, x => x.Message.Contains(ApiKey) || x.Message.Contains("Provisional"));
    }

    [Fact]
    public async Task Complete_ErrorAfterFinishAndBeforeDone_RejectsAnswerWithoutLoggingErrorBody()
    {
        var error = Event(new { error = new { message = ApiKey } });
        var handler = Stream(Chunk("Provisional", "stop") + error + Done);

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.ProviderFailed, result.Error);
        Assert.DoesNotContain(_logger.Entries, x => x.Message.Contains(ApiKey) || x.Message.Contains("Provisional"));
    }

    [Fact]
    public async Task Complete_MissingDone_FailsEvenAfterFinishReason()
    {
        var result = await CreateSut(Stream(Chunk("Provisional", "stop"))).CompleteAsync(Prompt, CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.ProviderFailed, result.Error);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Complete_CredentialEchoInModelOrSplitDeltas_FailsBeforeDelivery(bool inModel)
    {
        var events = inModel ? Chunk("Answer", "stop", ApiKey) : Chunk(ApiKey[..4]) + Chunk("\0" + ApiKey[4..^1], "length");
        var handler = Stream(events + Done);

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None, (_, _) =>
            throw new InvalidOperationException("Unexpected delivery"));

        Assert.Equal(ErrorMessages.Assistant.ProviderFailed, result.Error);
    }

    [Theory]
    [InlineData(HttpStatusCode.TemporaryRedirect)]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.TooManyRequests)]
    public async Task Complete_UpstreamFailure_NeverRetriesOrLogsContent(HttpStatusCode status)
    {
        var handler = new MockHttpMessageHandler().WithJsonResponse(new { error = ApiKey }, status);

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.ProviderFailed, result.Error);
        Assert.Single(handler.SentRequests);
        var log = Assert.Single(_logger.Entries);
        Assert.Equal((int)status, Assert.IsType<int>(log.Values.Single(v => v.Key == "StatusCode").Value));
        Assert.DoesNotContain(ApiKey, log.Message);
        Assert.DoesNotContain(Prompt.UserMessage, log.Message);
        Assert.Null(log.Exception);
    }

    [Fact]
    public async Task Complete_UnterminatedEvent_EnforcesByteLimit()
    {
        var handler = Stream("data: " + new string('x', ProviderResponseStream.MaxBytes));

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.ProviderFailed, result.Error);
    }

    [Fact]
    public async Task Complete_ChunkedStreamWithoutLength_EnforcesLimitBeforeValidAnswer()
    {
        var pipe = new Pipe(new PipeOptions(pauseWriterThreshold: 0));
        var events = ": " + new string('x', ProviderResponseStream.MaxBytes) + "\n\n" + Chunk("Hello", "stop") + Done;
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(events));
        await pipe.Writer.CompleteAsync();
        var content = new StreamContent(pipe.Reader.AsStream());
        Assert.Null(content.Headers.ContentLength);
        var handler = new MockHttpMessageHandler().WithContent(content);

        var result = await CreateSut(handler).CompleteAsync(Prompt, CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.ProviderFailed, result.Error);
        Assert.Single(handler.SentRequests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Complete_TimeoutDuringDelivery_HonorsCallerCancellationFirst(bool cancelCaller)
    {
        using var caller = new CancellationTokenSource();
        var sut = CreateSut(Stream(Chunk("Hello", "stop") + Done));

        var pending = sut.CompleteAsync(Prompt, caller.Token, (_, token) =>
        {
            _clock.Advance(TimeSpan.FromSeconds(16));
            if (cancelCaller)
            {
                caller.Cancel();
            }
            return Task.FromCanceled(token);
        });

        if (cancelCaller)
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        else
        {
            Assert.Equal(ErrorMessages.Assistant.ProviderTimeout, (await pending).Error);
        }
    }

    [Fact]
    public async Task Complete_DisconnectedConsumer_PropagatesWriteFailure()
    {
        var failure = new IOException("Client closed");
        var sut = CreateSut(Stream(Chunk("Hello", "stop") + Done));

        var thrown = await Assert.ThrowsAsync<IOException>(() =>
            sut.CompleteAsync(Prompt, CancellationToken.None, (_, _) => throw failure));

        Assert.Same(failure, thrown);
        Assert.Empty(_logger.Entries);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Complete_StreamsBeforeEofAndDistinguishesCallerCancellationFromTimeout(bool callerCancels)
    {
        var pipe = new Pipe();
        // Make the first event immediately readable, then keep the writer open so the next
        // read must wait for cancellation. No worker scheduling is needed to publish the event.
        await pipe.Writer.WriteAsync(Encoding.UTF8.GetBytes(Chunk("First")));
        var handler = new MockHttpMessageHandler().WithContent(new StreamContent(pipe.Reader.AsStream()));
        using var caller = new CancellationTokenSource();
        var first = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = CreateSut(handler).CompleteAsync(Prompt, caller.Token, (delta, _) =>
        {
            first.SetResult(delta);
            return Task.CompletedTask;
        });

        Assert.Equal("First", await first.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(pending.IsCompleted);

        if (callerCancels)
        {
            await caller.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        }
        else
        {
            _clock.Advance(TimeSpan.FromSeconds(16));
            Assert.Equal(ErrorMessages.Assistant.ProviderTimeout, (await pending).Error);
        }

        await pipe.Writer.CompleteAsync();
    }
}
