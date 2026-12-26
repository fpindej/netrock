using System.Net;
using System.Net.Http.Json;
using MyProject.Api.Tests.Contracts;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Features.Jobs.Dtos;
using MyProject.Application.Identity.Constants;
using MyProject.Shared;

namespace MyProject.Api.Tests.Controllers;

public class JobsControllerTests : IClassFixture<CustomWebApplicationFactory>, IDisposable
{
    private static readonly DateTimeOffset NextRetryAt = new(2025, 6, 15, 12, 0, 30, TimeSpan.Zero);

    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public JobsControllerTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _factory.ResetMocks();
        _client = factory.CreateClient();
    }

    public void Dispose() => _client.Dispose();

    private HttpRequestMessage Get(string url, string auth) =>
        new(HttpMethod.Get, url) { Headers = { { "Authorization", auth } } };

    private HttpRequestMessage Post(string url, string auth) =>
        new(HttpMethod.Post, url) { Headers = { { "Authorization", auth } } };

    private HttpRequestMessage Delete(string url, string auth) =>
        new(HttpMethod.Delete, url) { Headers = { { "Authorization", auth } } };

    #region ListJobs

    [Fact]
    public async Task ListJobs_WithPermission_Returns200()
    {
        _factory.JobManagementService.GetRecurringJobsAsync()
            .Returns(new List<RecurringJobOutput>
            {
                new("cleanup-job", "0 0 * * *", null, null, "Scheduled", JobRunOutcome.Retrying, NextRetryAt, false, null)
            });

        var response = await _client.SendAsync(
            Get("/api/v1/admin/jobs", TestAuth.WithPermissions(AppPermissions.Jobs.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<List<RecurringJobResponse>>();
        Assert.NotNull(body);
        Assert.Single(body);
        Assert.Equal("cleanup-job", body[0].Id);
        Assert.Equal("0 0 * * *", body[0].Cron);
        Assert.Equal("Scheduled", body[0].LastStatus);
        Assert.Equal("Retrying", body[0].LastRunOutcome);
        Assert.Equal(NextRetryAt, body[0].NextRetryAt);
    }

    [Fact]
    public async Task ListJobs_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Get("/api/v1/admin/jobs", TestAuth.User()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ListJobs_Unauthenticated_Returns401()
    {
        using var anonClient = _factory.CreateClient();

        var response = await anonClient.GetAsync("/api/v1/admin/jobs");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    #endregion

    #region GetJob

    [Fact]
    public async Task GetJob_WithPermission_Returns200()
    {
        _factory.JobManagementService.GetRecurringJobDetailAsync("test-job")
            .Returns(Result<RecurringJobDetailOutput>.Success(
                new RecurringJobDetailOutput(
                    "test-job", "0 * * * *", null, null, "Scheduled", JobRunOutcome.Retrying, NextRetryAt, false, null, [])));

        var response = await _client.SendAsync(
            Get("/api/v1/admin/jobs/test-job", TestAuth.WithPermissions(AppPermissions.Jobs.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<RecurringJobDetailResponse>();
        Assert.NotNull(body);
        Assert.Equal("test-job", body.Id);
        Assert.Equal("0 * * * *", body.Cron);
        Assert.Equal("Scheduled", body.LastStatus);
        Assert.Equal("Retrying", body.LastRunOutcome);
        Assert.Equal(NextRetryAt, body.NextRetryAt);
    }

    [Fact]
    public async Task GetJob_NotFound_Returns404()
    {
        _factory.JobManagementService.GetRecurringJobDetailAsync("nonexistent")
            .Returns(Result<RecurringJobDetailOutput>.Failure(ErrorMessages.Jobs.NotFound, ErrorType.NotFound));

        var response = await _client.SendAsync(
            Get("/api/v1/admin/jobs/nonexistent", TestAuth.WithPermissions(AppPermissions.Jobs.View)));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    #endregion

    #region TriggerJob

    [Fact]
    public async Task TriggerJob_WithPermission_Returns204()
    {
        // The caller id is the audit actor, so it must reach the service unchanged
        var callerId = Guid.NewGuid();
        _factory.JobManagementService.TriggerJobAsync(callerId, "test-job")
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Post("/api/v1/admin/jobs/test-job/trigger",
                TestAuth.WithUserAndPermissions(callerId, AppPermissions.Jobs.Manage)));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await _factory.JobManagementService.Received(1).TriggerJobAsync(callerId, "test-job");
    }

    [Fact]
    public async Task TriggerJob_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Post("/api/v1/admin/jobs/test-job/trigger", TestAuth.WithPermissions(AppPermissions.Jobs.View)));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    #endregion

    #region RemoveJob

    [Fact]
    public async Task RemoveJob_WithPermission_Returns204()
    {
        var callerId = Guid.NewGuid();
        _factory.JobManagementService.RemoveJobAsync(callerId, "test-job")
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Delete("/api/v1/admin/jobs/test-job",
                TestAuth.WithUserAndPermissions(callerId, AppPermissions.Jobs.Manage)));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await _factory.JobManagementService.Received(1).RemoveJobAsync(callerId, "test-job");
    }

    [Fact]
    public async Task RemoveJob_AlreadyRemoved_Returns404ProblemDetails()
    {
        // A second removal of a job (also one that waited for an overlapping removal) finds it gone
        _factory.JobManagementService.RemoveJobAsync(Arg.Any<Guid>(), "test-job")
            .Returns(Result.Failure(ErrorMessages.Jobs.NotFound, ErrorType.NotFound));

        var response = await _client.SendAsync(
            Delete("/api/v1/admin/jobs/test-job", TestAuth.WithPermissions(AppPermissions.Jobs.Manage)));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, 404, ErrorMessages.Jobs.NotFound);
    }

    #endregion

    #region PauseJob

    [Fact]
    public async Task PauseJob_WithPermission_Returns204()
    {
        var callerId = Guid.NewGuid();
        _factory.JobManagementService.PauseJobAsync(callerId, "test-job")
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Post("/api/v1/admin/jobs/test-job/pause",
                TestAuth.WithUserAndPermissions(callerId, AppPermissions.Jobs.Manage)));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await _factory.JobManagementService.Received(1).PauseJobAsync(callerId, "test-job");
    }

    #endregion

    #region ResumeJob

    [Fact]
    public async Task ResumeJob_WithPermission_Returns204()
    {
        var callerId = Guid.NewGuid();
        _factory.JobManagementService.ResumeJobAsync(callerId, "test-job")
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Post("/api/v1/admin/jobs/test-job/resume",
                TestAuth.WithUserAndPermissions(callerId, AppPermissions.Jobs.Manage)));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await _factory.JobManagementService.Received(1).ResumeJobAsync(callerId, "test-job");
    }

    #endregion

    #region RestoreJobs

    [Fact]
    public async Task RestoreJobs_WithPermission_Returns204()
    {
        var callerId = Guid.NewGuid();
        _factory.JobManagementService.RestoreJobsAsync(callerId)
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Post("/api/v1/admin/jobs/restore",
                TestAuth.WithUserAndPermissions(callerId, AppPermissions.Jobs.Manage)));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await _factory.JobManagementService.Received(1).RestoreJobsAsync(callerId);
    }

    [Fact]
    public async Task RestoreJobs_Failure_Returns400()
    {
        _factory.JobManagementService.RestoreJobsAsync(Arg.Any<Guid>())
            .Returns(Result.Failure(ErrorMessages.Jobs.RestoreFailed));

        var response = await _client.SendAsync(
            Post("/api/v1/admin/jobs/restore", TestAuth.WithPermissions(AppPermissions.Jobs.Manage)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task RestoreJobs_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Post("/api/v1/admin/jobs/restore", TestAuth.User()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    #endregion
}
