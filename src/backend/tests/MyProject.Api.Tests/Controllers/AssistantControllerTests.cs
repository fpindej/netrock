using System.Text;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Identity;
using MyProject.Application.Tenancy;
using MyProject.Shared;
using MyProject.WebApi.Features.Assistant;
using MyProject.WebApi.Features.Assistant.Dtos;
using MyProject.WebApi.Features.Assistant.Dtos.AskForHelp;

namespace MyProject.Api.Tests.Controllers;

/// <summary>
/// The workspace help and status actions on a constructed controller, so the NDJSON framing, the error mapping and
/// the membership pin are checked without a workspace database. Admission, grants and row security are covered
/// against PostgreSQL in <c>WorkspaceAssistantApiTests</c>.
/// </summary>
public sealed class AssistantControllerTests
{
    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _account = Guid.NewGuid();
    private readonly Guid _membership = Guid.NewGuid();
    private readonly IAssistantService _assistant = Substitute.For<IAssistantService>();
    private readonly IWorkspaceAccess _access = Substitute.For<IWorkspaceAccess>();
    private readonly IUserContext _user = Substitute.For<IUserContext>();

    public AssistantControllerTests()
    {
        _user.UserId.Returns(_account);
        _access.ForMember(_tenant, _account).Returns(new WorkspaceAccess(_tenant, "Team", _membership, false, []));
    }

    private AssistantController Controller(HttpContext context) =>
        new(_assistant, _access, _user) { ControllerContext = new ControllerContext { HttpContext = context } };

    private static DefaultHttpContext Context(bool stream, Stream? body = null)
    {
        var context = new DefaultHttpContext();
        if (stream)
        {
            context.Request.Headers.Accept = "application/x-ndjson";
        }
        context.Response.Body = body ?? new MemoryStream();
        context.Features.Set<IHttpResponseFeature>(new ServerResponseFeature(context.Response.Body));
        return context;
    }

    private AskWorkspaceAssistantRequest Question(Guid? membership = null, string? routeLabel = "Settings") => new()
    {
        Question = "How do I enable 2FA?",
        Locale = "cs",
        RouteLabel = routeLabel,
        Provider = "Default",
        Model = "basic",
        ExpectedMembershipId = membership ?? _membership
    };

    private static string Body(HttpContext context) =>
        Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());

    [Fact]
    public async Task GetWorkspaceAssistantStatus_AdmittedMember_ReturnsTheStatus()
    {
        _assistant.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(new AssistantStatusOutput(true, "basic")
        {
            Provider = "Default",
            MembershipId = _membership,
            UserLimit = 3
        });

        var result = await Controller(Context(false)).GetWorkspaceAssistantStatus(_tenant, default);

        var response = Assert.IsType<AssistantStatusResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.True(response.IsAvailable);
        Assert.Equal(("basic", "Default", _membership, 3), (response.Model, response.Provider, response.MembershipId, response.UserLimit));
    }

    [Fact]
    public async Task GetWorkspaceAssistantStatus_NoAdmissionForCaller_Returns404AndNeverReads()
    {
        _user.UserId.Returns(Guid.NewGuid());

        var result = await Controller(Context(false)).GetWorkspaceAssistantStatus(_tenant, default);

        Assert.IsType<NotFoundResult>(result.Result);
        await _assistant.DidNotReceiveWithAnyArgs().GetStatusAsync(default);
    }

    [Fact]
    public async Task AskWorkspaceAssistant_OtherMembership_Returns404AndNeverAsks()
    {
        var result = await Controller(Context(false)).AskWorkspaceAssistant(_tenant, Question(Guid.NewGuid()), default);

        Assert.IsType<NotFoundResult>(result.Result);
        Assert.Empty(_assistant.ReceivedCalls());
    }

    [Fact]
    public async Task AskWorkspaceAssistant_Valid_ReturnsTheAnswerAndSendsOnlyTheMappedInput()
    {
        _assistant.AskAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>())
            .Returns(Result<AssistantAnswerOutput>.Success(new AssistantAnswerOutput("Open Settings.", "basic") { Provider = "Default" }));

        var result = await Controller(Context(false)).AskWorkspaceAssistant(_tenant, Question(routeLabel: " "), default);

        var answer = Assert.IsType<AssistantAnswerResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(("Open Settings.", "basic", "Default"), (answer.Answer, answer.Model, answer.Provider));
        // A blank route label is dropped, and the membership pin never reaches the service.
        await _assistant.Received(1).AskAsync(
            new AssistantQuestionInput("How do I enable 2FA?", "cs", null) { Provider = "Default", Model = "basic" },
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("assistant_not_available", 404)]
    [InlineData("assistant_quota_exceeded", 400)]
    [InlineData("assistant_reservation_conflict", 409)]
    [InlineData("assistant_provider_failed", 424)]
    [InlineData("assistant_provider_timeout", 424)]
    [InlineData("assistant_no_answer", 424)]
    public async Task AskWorkspaceAssistant_Failure_MapsToProblemWithCode(string code, int status)
    {
        var (error, type) = code switch
        {
            "assistant_not_available" => (ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound),
            "assistant_quota_exceeded" => (ErrorMessages.Assistant.QuotaExceeded, ErrorType.Validation),
            "assistant_reservation_conflict" => (ErrorMessages.Assistant.ReservationConflict, ErrorType.Conflict),
            "assistant_provider_failed" => (ErrorMessages.Assistant.ProviderFailed, ErrorType.DependencyFailed),
            "assistant_provider_timeout" => (ErrorMessages.Assistant.ProviderTimeout, ErrorType.DependencyFailed),
            _ => (ErrorMessages.Assistant.NoAnswer, ErrorType.DependencyFailed)
        };
        _assistant.AskAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>())
            .Returns(Result<AssistantAnswerOutput>.Failure(error, type));

        var result = await Controller(Context(false)).AskWorkspaceAssistant(_tenant, Question(), default);

        var problem = Assert.IsType<ProblemDetails>(Assert.IsType<ObjectResult>(result.Result).Value);
        Assert.Equal(status, problem.Status);
        Assert.Equal(code, problem.Extensions["code"]?.ToString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AskWorkspaceAssistant_Stream_WritesEachDeltaBeforeTheTerminalFrame(bool success)
    {
        var context = Context(true);
        _assistant.AskAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>(),
            Arg.Any<Func<string, CancellationToken, Task>>()).Returns(async call =>
        {
            await call.Arg<Func<string, CancellationToken, Task>>()("first\nline", call.Arg<CancellationToken>());
            // The delta is on the wire before the service decides the outcome.
            Assert.Equal("{\"delta\":\"first\\nline\"}\n", Body(context));
            return success
                ? Result<AssistantAnswerOutput>.Success(new AssistantAnswerOutput("first\nline", "reported") { Provider = "Gateway" })
                : Result<AssistantAnswerOutput>.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound);
        });

        var result = await Controller(context).AskWorkspaceAssistant(_tenant, Question(), default);

        Assert.IsType<EmptyResult>(result.Result);
        Assert.Equal("application/x-ndjson", context.Response.ContentType);
        Assert.Equal("no-store, no-transform", context.Response.Headers.CacheControl.ToString());
        var terminal = success ? "{\"model\":\"reported\",\"provider\":\"Gateway\"}" : "{\"code\":\"assistant_not_available\"}";
        Assert.Equal($"{{\"delta\":\"first\\nline\"}}\n{terminal}\n", Body(context));
    }

    [Fact]
    public async Task AskWorkspaceAssistant_StreamFailsBeforeAnyDelta_ReturnsAProblem()
    {
        var context = Context(true);
        _assistant.AskAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>(),
                Arg.Any<Func<string, CancellationToken, Task>>())
            .Returns(Result<AssistantAnswerOutput>.Failure(ErrorMessages.Assistant.QuotaExceeded, ErrorType.Validation));

        var result = await Controller(context).AskWorkspaceAssistant(_tenant, Question(), default);

        Assert.Equal(400, Assert.IsType<ProblemDetails>(Assert.IsType<ObjectResult>(result.Result).Value).Status);
        Assert.Empty(Body(context));
    }

    [Fact]
    public async Task AskWorkspaceAssistant_Stream_WriteFailsBeforeAbort_DoesNotWriteAnotherFrame()
    {
        using var body = new DisconnectedStream();
        var context = Context(true, body);
        var lifetime = Substitute.For<IHttpRequestLifetimeFeature>();
        context.Features.Set(lifetime);
        _assistant.AskAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>(),
            Arg.Any<Func<string, CancellationToken, Task>>()).Returns(async call =>
        {
            await call.Arg<Func<string, CancellationToken, Task>>()("first", call.Arg<CancellationToken>());
            return Result<AssistantAnswerOutput>.Success(new AssistantAnswerOutput("first", "model"));
        });

        var result = await Controller(context).AskWorkspaceAssistant(_tenant, Question(), context.RequestAborted);

        Assert.IsType<EmptyResult>(result.Result);
        Assert.Equal(1, body.Attempts);
        lifetime.Received(1).Abort();
    }

    // Like a server, the response counts as started once a byte reaches the client.
    private sealed class ServerResponseFeature(Stream body) : HttpResponseFeature
    {
        public override bool HasStarted => body.Length > 0;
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
}
