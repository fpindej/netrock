using System.Net.Http.Json;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using MyProject.Api.Tests.Contracts;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Identity;
using MyProject.Application.Tenancy;
using MyProject.Shared;
using MyProject.WebApi.Features.Assistant.Dtos.AskForHelp;
using MyProject.WebApi.Features.Assistant;

namespace MyProject.Api.Tests.Controllers;

public class AssistantControllerTests : IClassFixture<CustomWebApplicationFactory>, IDisposable
{
    private const string StatusUrl = "/api/v1/assistant/status";
    private const string HelpUrl = "/api/v1/assistant/help";

    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public AssistantControllerTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _factory.ResetMocks();
        _client = factory.CreateClient();
    }

    public void Dispose() => _client.Dispose();

    private static HttpRequestMessage Get(string url, string? auth)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (auth is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", auth);
        }

        return request;
    }

    private static HttpRequestMessage Post(string url, string? auth, object body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        if (auth is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", auth);
        }

        return request;
    }

    private static string CanUse() => TestAuth.WithPermissions(AppPermissions.Assistant.Use);

    private static object ValidQuestion(string? routeLabel = "Settings") =>
        new { question = "How do I enable 2FA?", locale = "cs", routeLabel };

    private static async Task<string?> CodeOf(HttpResponseMessage response)
    {
        var problem = await response.Content.ReadFromJsonAsync<Dictionary<string, object?>>();
        return problem?["code"]?.ToString();
    }

    #region GetStatus

    [Fact]
    public async Task GetStatus_Available_ReturnsTheModel()
    {
        _factory.AssistantService.GetStatusAsync(Arg.Any<CancellationToken>())
            .Returns(new AssistantStatusOutput(true, "claude-test"));

        var response = await _client.SendAsync(Get(StatusUrl, CanUse()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new AssistantStatusContract(true, "claude-test"),
            await response.Content.ReadFromJsonAsync<AssistantStatusContract>());
    }

    [Fact]
    public async Task GetStatus_Unavailable_ReturnsFalseWithoutAModel()
    {
        _factory.AssistantService.GetStatusAsync(Arg.Any<CancellationToken>())
            .Returns(new AssistantStatusOutput(false, null));

        var response = await _client.SendAsync(Get(StatusUrl, CanUse()));

        Assert.Equal(new AssistantStatusContract(false, null),
            await response.Content.ReadFromJsonAsync<AssistantStatusContract>());
    }

    [Fact]
    public async Task GetStatus_Unauthenticated_Returns401()
    {
        var response = await _client.SendAsync(Get(StatusUrl, null));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task GetStatus_WithoutPermission_Returns403AndNeverReads()
    {
        var response = await _client.SendAsync(Get(StatusUrl, TestAuth.User()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await _factory.AssistantService.DidNotReceive().GetStatusAsync(Arg.Any<CancellationToken>());
    }

    #endregion

    #region AskForHelp

    [Fact]
    public async Task AskForHelp_Stream_WriteFailsBeforeAbort_DoesNotWriteAnotherFrame()
    {
        var context = new DefaultHttpContext();
        var lifetime = Substitute.For<IHttpRequestLifetimeFeature>();
        context.Features.Set(lifetime);
        context.Request.Headers.Accept = "application/x-ndjson";
        using var body = new DisconnectedStream();
        context.Response.Body = body;
        var controller = new AssistantController(_factory.AssistantService, Substitute.For<IWorkspaceAccess>(), Substitute.For<IUserContext>())
        {
            ControllerContext = new ControllerContext { HttpContext = context }
        };
        _factory.AssistantService.AskAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>(),
            Arg.Any<Func<string, CancellationToken, Task>>()).Returns(async call =>
        {
            await call.Arg<Func<string, CancellationToken, Task>>()("first", call.Arg<CancellationToken>());
            return Result<AssistantAnswerOutput>.Success(new AssistantAnswerOutput("first", "model"));
        });

        var result = await controller.AskForHelp(new AskForHelpRequest { Question = "Help", Locale = "en" },
            context.RequestAborted);

        Assert.IsType<EmptyResult>(result.Result);
        Assert.Equal(1, body.Attempts);
        lifetime.Received(1).Abort();
    }

    private sealed class DisconnectedStream : MemoryStream
    {
        public int Attempts { get; private set; }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            Attempts++;
            throw new IOException("Client disconnected");
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AskForHelp_Stream_FlushesBeforeTerminalResult(bool success)
    {
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _factory.AssistantService.AskAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>(),
            Arg.Any<Func<string, CancellationToken, Task>>()).Returns(async call =>
        {
            var send = call.Arg<Func<string, CancellationToken, Task>>();
            await send("first\nline", call.Arg<CancellationToken>());
            await finish.Task.WaitAsync(TimeSpan.FromSeconds(5));
            return success
                ? Result<AssistantAnswerOutput>.Success(new AssistantAnswerOutput("first\nline", "reported") { Provider = "Gateway" })
                : Result<AssistantAnswerOutput>.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound);
        });
        using var request = Post(HelpUrl, CanUse(), ValidQuestion());
        request.Headers.Accept.ParseAdd("application/x-ndjson");

        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal("application/x-ndjson", response.Content.Headers.ContentType?.MediaType);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync());
        Assert.Equal("{\"delta\":\"first\\nline\"}", await reader.ReadLineAsync());
        finish.SetResult();
        Assert.Equal(success ? "{\"model\":\"reported\",\"provider\":\"Gateway\"}" : "{\"code\":\"assistant_not_available\"}",
            await reader.ReadLineAsync());
        Assert.Null(await reader.ReadLineAsync());
    }

    [Fact]
    public async Task AskForHelp_Stream_WithoutPermission_NeverAsks()
    {
        using var request = Post(HelpUrl, TestAuth.User(), ValidQuestion());
        request.Headers.Accept.ParseAdd("application/x-ndjson");

        using var response = await _client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await _factory.AssistantService.DidNotReceiveWithAnyArgs().AskAsync(default!, default);
    }

    [Fact]
    public async Task AskForHelp_Valid_ReturnsTheAnswer()
    {
        _factory.AssistantService.AskAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>())
            .Returns(Result<AssistantAnswerOutput>.Success(new AssistantAnswerOutput("Open Settings.", "claude-test")));

        var response = await _client.SendAsync(Post(HelpUrl, CanUse(), ValidQuestion()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new AssistantAnswerContract("Open Settings.", "claude-test"),
            await response.Content.ReadFromJsonAsync<AssistantAnswerContract>());
        await _factory.AssistantService.Received(1).AskAsync(
            new AssistantQuestionInput("How do I enable 2FA?", "cs", "Settings"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AskForHelp_BlankRouteLabel_IsDropped()
    {
        _factory.AssistantService.AskAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>())
            .Returns(Result<AssistantAnswerOutput>.Success(new AssistantAnswerOutput("ok", "m")));

        await _client.SendAsync(Post(HelpUrl, CanUse(), ValidQuestion(routeLabel: null)));

        await _factory.AssistantService.Received(1).AskAsync(
            new AssistantQuestionInput("How do I enable 2FA?", "cs", null), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AskForHelp_Unauthenticated_Returns401()
    {
        var response = await _client.SendAsync(Post(HelpUrl, null, ValidQuestion()));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task AskForHelp_PermissionRevoked_Returns403AndNeverAsks()
    {
        var response = await _client.SendAsync(Post(HelpUrl, TestAuth.User(), ValidQuestion()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Equal("auth_insufficient_permissions", await CodeOf(response));
        await _factory.AssistantService.DidNotReceive()
            .AskAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AskForHelp_WithOnlyTheManagePermission_Returns403AndNeverAsks()
    {
        var auth = TestAuth.WithPermissions(AppPermissions.AssistantSettings.Manage);

        var help = await _client.SendAsync(Post(HelpUrl, auth, ValidQuestion()));
        var status = await _client.SendAsync(Get(StatusUrl, auth));

        Assert.Equal(HttpStatusCode.Forbidden, help.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, status.StatusCode);
        await _factory.AssistantService.DidNotReceive()
            .AskAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>());
        await _factory.AssistantService.DidNotReceive().GetStatusAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AskForHelp_NotAvailable_Returns404WithCode()
    {
        _factory.AssistantService.AskAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>())
            .Returns(Result<AssistantAnswerOutput>.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound));

        var response = await _client.SendAsync(Post(HelpUrl, CanUse(), ValidQuestion()));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("assistant_not_available", await CodeOf(response));
    }

    [Theory]
    [InlineData("assistant_provider_failed")]
    [InlineData("assistant_provider_timeout")]
    [InlineData("assistant_no_answer")]
    public async Task AskForHelp_ProviderFailure_Returns424WithCode(string code)
    {
        var error = new[] { ErrorMessages.Assistant.ProviderFailed, ErrorMessages.Assistant.ProviderTimeout, ErrorMessages.Assistant.NoAnswer }
            .Single(e => e.Code == code);
        _factory.AssistantService.AskAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>())
            .Returns(Result<AssistantAnswerOutput>.Failure(error, ErrorType.DependencyFailed));

        var response = await _client.SendAsync(Post(HelpUrl, CanUse(), ValidQuestion()));

        Assert.Equal(HttpStatusCode.FailedDependency, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<Dictionary<string, object?>>();
        Assert.Equal(code, problem?["code"]?.ToString());
        Assert.Equal("https://www.rfc-editor.org/rfc/rfc4918#section-11.4", problem?["type"]?.ToString());
    }

    [Theory]
    [InlineData("", "en", null)]
    [InlineData("   ", "en", null)]
    [InlineData("ok", "", null)]
    [InlineData("ok", "english please", null)]
    [InlineData("ok", "en", "https://example.com/settings?token=1")]
    [InlineData("ok", "en", "<script>")]
    public async Task AskForHelp_InvalidInput_Returns400(string question, string locale, string? routeLabel)
    {
        var response = await _client.SendAsync(Post(HelpUrl, CanUse(), new { question, locale, routeLabel }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("validation_failed", await CodeOf(response));
        await _factory.AssistantService.DidNotReceive()
            .AskAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AskForHelp_TooLongQuestion_Returns400()
    {
        var response = await _client.SendAsync(Post(HelpUrl, CanUse(),
            new { question = new string('a', 1001), locale = "en" }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    #endregion
}
