using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Features.Assistant.Tools;
using MyProject.Application.Features.Assistant.Tools.Dtos;
using MyProject.Application.Features.Jobs.Dtos;
using MyProject.Application.Identity.Constants;
using MyProject.Shared;

namespace MyProject.Api.Tests.Controllers;

public class AssistantToolsControllerTests : IClassFixture<CustomWebApplicationFactory>, IDisposable
{
    private const string BaseUrl = "/api/v1/assistant/tools";
    private const string JobId = "expired-refresh-token-cleanup";
    private static readonly string Token = new('A', 43);

    private static readonly string[] ReadPermissions =
        [AppPermissions.Assistant.Use, AppPermissions.Assistant.Tools, AppPermissions.Jobs.View];

    private static readonly string[] ActionPermissions =
        [.. ReadPermissions, AppPermissions.Assistant.Actions, AppPermissions.Jobs.Manage];

    private readonly IAssistantToolService _tools = Substitute.For<IAssistantToolService>();
    private readonly WebApplicationFactory<Program> _host;
    private readonly HttpClient _client;

    public AssistantToolsControllerTests(CustomWebApplicationFactory factory)
    {
        factory.ResetMocks();
        _host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAssistantToolService>();
            services.AddSingleton(_tools);
        }));
        _client = _host.CreateClient();
    }

    public void Dispose()
    {
        _client.Dispose();
        _host.Dispose();
        GC.SuppressFinalize(this);
    }

    private static HttpRequestMessage Request(HttpMethod method, string url, string? auth, object? body = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }

        if (auth is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", auth);
        }

        return request;
    }

    private static string Without(string[] permissions, string missing) =>
        TestAuth.WithPermissions(permissions.Where(p => p != missing).ToArray());

    private static async Task<string?> CodeOf(HttpResponseMessage response)
    {
        var problem = await response.Content.ReadFromJsonAsync<Dictionary<string, object?>>();
        return problem?["code"]?.ToString();
    }

    private static object ConfirmBody(string? operation = "Pause", string jobId = JobId) =>
        new { approvalToken = Token, operation, jobId };

    #region Reads

    [Fact]
    public async Task ListJobs_Unauthenticated_Returns401()
    {
        var response = await _client.SendAsync(Request(HttpMethod.Get, $"{BaseUrl}/jobs", null));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData(AppPermissions.Assistant.Use)]
    [InlineData(AppPermissions.Assistant.Tools)]
    [InlineData(AppPermissions.Jobs.View)]
    public async Task ListJobs_MissingPermission_Returns403AndNeverReads(string missing)
    {
        var response = await _client.SendAsync(Request(HttpMethod.Get, $"{BaseUrl}/jobs", Without(ReadPermissions, missing)));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await _tools.DidNotReceive().ListJobsAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ListJobs_Success_ReturnsTheContract()
    {
        var next = new DateTimeOffset(2026, 12, 2, 3, 0, 0, TimeSpan.Zero);
        _tools.ListJobsAsync(Arg.Any<CancellationToken>()).Returns(Result<AssistantJobListOutput>.Success(
            new AssistantJobListOutput(
                [new AssistantJobOutput(JobId, "0 3 * * *", false, next, null, JobRunOutcome.Failed, null)], true)));

        var response = await _client.SendAsync(Request(HttpMethod.Get, $"{BaseUrl}/jobs", TestAuth.WithPermissions(ReadPermissions)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JobListContract>();
        Assert.NotNull(body);
        Assert.True(body.Truncated);
        Assert.Equal(new JobContract(JobId, "0 3 * * *", false, next, null, "Failed", null), Assert.Single(body.Jobs));
    }

    [Fact]
    public async Task ListJobs_Unavailable_Returns404WithCode()
    {
        _tools.ListJobsAsync(Arg.Any<CancellationToken>()).Returns(
            Result<AssistantJobListOutput>.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound));

        var response = await _client.SendAsync(Request(HttpMethod.Get, $"{BaseUrl}/jobs", TestAuth.WithPermissions(ReadPermissions)));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal("assistant_not_available", await CodeOf(response));
    }

    [Fact]
    public async Task GetJob_Success_ReturnsRunsWithoutErrorText()
    {
        var at = new DateTimeOffset(2026, 12, 1, 3, 0, 0, TimeSpan.Zero);
        _tools.GetJobAsync(JobId, Arg.Any<CancellationToken>()).Returns(Result<AssistantJobDetailOutput>.Success(
            new AssistantJobDetailOutput(
                new AssistantJobOutput(JobId, "0 3 * * *", true, null, at, JobRunOutcome.Succeeded, null),
                [new AssistantJobRunOutput("Succeeded", at, TimeSpan.FromMilliseconds(1500))])));

        var response = await _client.SendAsync(Request(HttpMethod.Get, $"{BaseUrl}/jobs/{JobId}", TestAuth.WithPermissions(ReadPermissions)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JobDetailContract>();
        Assert.NotNull(body);
        Assert.Equal(new RunContract("Succeeded", at, 1500), Assert.Single(body.RecentRuns));
        Assert.True(body.Job.IsPaused);
        Assert.DoesNotContain("error", await response.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetJob_InvalidJobId_Returns404WithoutCallingTheService()
    {
        var response = await _client.SendAsync(Request(HttpMethod.Get, $"{BaseUrl}/jobs/bad%20id", TestAuth.WithPermissions(ReadPermissions)));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await _tools.DidNotReceiveWithAnyArgs().GetJobAsync(default!, default);
    }

    #endregion

    #region Propose

    [Theory]
    [InlineData(AppPermissions.Assistant.Actions)]
    [InlineData(AppPermissions.Jobs.Manage)]
    [InlineData(AppPermissions.Assistant.Tools)]
    public async Task Propose_MissingPermission_Returns403AndNeverProposes(string missing)
    {
        var response = await _client.SendAsync(Request(HttpMethod.Post, $"{BaseUrl}/jobs/{JobId}/proposals",
            Without(ActionPermissions, missing), new { operation = "Pause" }));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await _tools.DidNotReceiveWithAnyArgs().ProposeJobActionAsync(default!, default, default);
    }

    [Fact]
    public async Task Propose_UnknownOperation_Returns400()
    {
        var response = await _client.SendAsync(Request(HttpMethod.Post, $"{BaseUrl}/jobs/{JobId}/proposals",
            TestAuth.WithPermissions(ActionPermissions), new { operation = 99 }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await _tools.DidNotReceiveWithAnyArgs().ProposeJobActionAsync(default!, default, default);
    }

    [Fact]
    public async Task Propose_Success_Returns201WithTheProposal()
    {
        var expires = new DateTimeOffset(2026, 12, 1, 9, 5, 0, TimeSpan.Zero);
        _tools.ProposeJobActionAsync(JobId, AssistantJobOperation.Pause, Arg.Any<CancellationToken>()).Returns(
            Result<AssistantActionProposalOutput>.Success(
                new AssistantActionProposalOutput(Token, AssistantJobOperation.Pause, JobId, false, expires)));

        var response = await _client.SendAsync(Request(HttpMethod.Post, $"{BaseUrl}/jobs/{JobId}/proposals",
            TestAuth.WithPermissions(ActionPermissions), new { operation = "Pause" }));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Equal(new ProposalContract(Token, "Pause", JobId, false, expires),
            await response.Content.ReadFromJsonAsync<ProposalContract>());
    }

    [Fact]
    public async Task Propose_AlreadyInState_Returns409Stale()
    {
        _tools.ProposeJobActionAsync(JobId, AssistantJobOperation.Resume, Arg.Any<CancellationToken>()).Returns(
            Result<AssistantActionProposalOutput>.Failure(ErrorMessages.Assistant.ActionStale, ErrorType.Conflict));

        var response = await _client.SendAsync(Request(HttpMethod.Post, $"{BaseUrl}/jobs/{JobId}/proposals",
            TestAuth.WithPermissions(ActionPermissions), new { operation = "Resume" }));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("assistant_action_stale", await CodeOf(response));
    }

    #endregion

    #region Confirm and cancel

    [Fact]
    public async Task Confirm_Success_ReturnsTheOutcome()
    {
        _tools.ConfirmJobActionAsync(new AssistantActionConfirmInput(Token, AssistantJobOperation.Pause, JobId),
                Arg.Any<CancellationToken>())
            .Returns(Result<AssistantActionResultOutput>.Success(
                new AssistantActionResultOutput(AssistantJobOperation.Pause, JobId, true)));

        var response = await _client.SendAsync(Request(HttpMethod.Post, $"{BaseUrl}/actions/confirm",
            TestAuth.WithPermissions(ActionPermissions), ConfirmBody()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new ResultContract("Pause", JobId, true), await response.Content.ReadFromJsonAsync<ResultContract>());
    }

    [Fact]
    public async Task Confirm_InvalidApproval_Returns409WithCode()
    {
        _tools.ConfirmJobActionAsync(Arg.Any<AssistantActionConfirmInput>(), Arg.Any<CancellationToken>()).Returns(
            Result<AssistantActionResultOutput>.Failure(ErrorMessages.Assistant.ApprovalInvalid, ErrorType.Conflict));

        var response = await _client.SendAsync(Request(HttpMethod.Post, $"{BaseUrl}/actions/confirm",
            TestAuth.WithPermissions(ActionPermissions), ConfirmBody()));

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("assistant_approval_invalid", await CodeOf(response));
    }

    [Theory]
    [InlineData("short", JobId)]
    [InlineData(null, "bad id")]
    public async Task Confirm_MalformedRequest_Returns400(string? token, string jobId)
    {
        var response = await _client.SendAsync(Request(HttpMethod.Post, $"{BaseUrl}/actions/confirm",
            TestAuth.WithPermissions(ActionPermissions), new { approvalToken = token ?? Token, operation = "Pause", jobId }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await _tools.DidNotReceiveWithAnyArgs().ConfirmJobActionAsync(default!, default);
    }

    [Fact]
    public async Task Confirm_WithoutActionsPermission_Returns403()
    {
        var response = await _client.SendAsync(Request(HttpMethod.Post, $"{BaseUrl}/actions/confirm",
            Without(ActionPermissions, AppPermissions.Assistant.Actions), ConfirmBody()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await _tools.DidNotReceiveWithAnyArgs().ConfirmJobActionAsync(default!, default);
    }

    [Fact]
    public async Task Cancel_Success_Returns204()
    {
        _tools.CancelJobActionAsync(Token, Arg.Any<CancellationToken>()).Returns(Result.Success());

        var response = await _client.SendAsync(Request(HttpMethod.Post, $"{BaseUrl}/actions/cancel",
            TestAuth.WithPermissions(AppPermissions.Assistant.Use), new { approvalToken = Token }));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await _tools.Received(1).CancelJobActionAsync(Token, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Cancel_WithoutAssistantUse_Returns403()
    {
        var response = await _client.SendAsync(Request(HttpMethod.Post, $"{BaseUrl}/actions/cancel",
            TestAuth.User(), new { approvalToken = Token }));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    #endregion

    private sealed record JobContract(
        string Id, string Cron, bool IsPaused, DateTimeOffset? NextExecution, DateTimeOffset? LastExecution,
        string LastRunOutcome, DateTimeOffset? NextRetryAt);

    private sealed record JobListContract(IReadOnlyList<JobContract> Jobs, bool Truncated);

    private sealed record RunContract(string Status, DateTimeOffset? StartedAt, long? DurationMs);

    private sealed record JobDetailContract(JobContract Job, IReadOnlyList<RunContract> RecentRuns);

    private sealed record ProposalContract(
        string ApprovalToken, string Operation, string JobId, bool IsPaused, DateTimeOffset ExpiresAt);

    private sealed record ResultContract(string Operation, string JobId, bool IsPaused);
}
