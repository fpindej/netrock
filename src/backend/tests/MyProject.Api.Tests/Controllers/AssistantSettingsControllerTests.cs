using System.Net;
using System.Net.Http.Json;
using MyProject.Api.Tests.Contracts;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Identity.Constants;
using MyProject.Shared;

namespace MyProject.Api.Tests.Controllers;

public class AssistantSettingsControllerTests : IClassFixture<CustomWebApplicationFactory>, IDisposable
{
    private const string Url = "/api/v1/admin/assistant";

    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public AssistantSettingsControllerTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _factory.ResetMocks();
        _client = factory.CreateClient();
    }

    public void Dispose() => _client.Dispose();

    private static HttpRequestMessage Request(HttpMethod method, string? auth, object? body = null)
    {
        var request = new HttpRequestMessage(method, Url) { Content = body is null ? null : JsonContent.Create(body) };
        if (auth is not null)
        {
            request.Headers.TryAddWithoutValidation("Authorization", auth);
        }

        return request;
    }

    private static string CanManage() => TestAuth.WithPermissions(AppPermissions.AssistantSettings.Manage);

    [Fact]
    public async Task Get_WithPermission_ReturnsTheSettings()
    {
        var updatedAt = new DateTime(2026, 12, 1, 9, 0, 0, DateTimeKind.Utc);
        _factory.AssistantSettingsService.GetAsync(Arg.Any<CancellationToken>())
            .Returns(new AssistantSettingsOutput(true, AssistantAvailability.DisabledByEnvironment, "claude-test", updatedAt));

        var response = await _client.SendAsync(Request(HttpMethod.Get, CanManage()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(new AssistantSettingsContract(true, "DisabledByEnvironment", "claude-test", updatedAt),
            await response.Content.ReadFromJsonAsync<AssistantSettingsContract>());
    }

    [Fact]
    public async Task Get_WithOnlyTheUsePermission_Returns403()
    {
        var response = await _client.SendAsync(Request(HttpMethod.Get, TestAuth.WithPermissions(AppPermissions.Assistant.Use)));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Get_Unauthenticated_Returns401()
    {
        var response = await _client.SendAsync(Request(HttpMethod.Get, null));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Put_WithPermission_SetsTheSwitchForTheCaller(bool isEnabled)
    {
        var callerId = Guid.NewGuid();
        _factory.AssistantSettingsService.SetEnabledAsync(Arg.Any<Guid>(), Arg.Any<bool>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var response = await _client.SendAsync(Request(HttpMethod.Put,
            TestAuth.WithUserAndPermissions(callerId, AppPermissions.AssistantSettings.Manage), new { isEnabled }));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await _factory.AssistantSettingsService.Received(1)
            .SetEnabledAsync(callerId, isEnabled, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Put_TenantAdminWithoutThePlatformPermission_Returns403AndChangesNothing()
    {
        var response = await _client.SendAsync(Request(HttpMethod.Put,
            TestAuth.Admin(AppPermissions.Users.View, AppPermissions.Assistant.Use), new { isEnabled = true }));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await _factory.AssistantSettingsService.DidNotReceive()
            .SetEnabledAsync(Arg.Any<Guid>(), Arg.Any<bool>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Put_Unauthenticated_Returns401()
    {
        var response = await _client.SendAsync(Request(HttpMethod.Put, null, new { isEnabled = true }));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("assistant_disabled_by_environment")]
    [InlineData("assistant_not_configured")]
    public async Task Put_OnRefused_Returns400WithCode(string code)
    {
        var error = code == ErrorMessages.Assistant.DisabledByEnvironment.Code
            ? ErrorMessages.Assistant.DisabledByEnvironment
            : ErrorMessages.Assistant.NotConfigured;
        _factory.AssistantSettingsService.SetEnabledAsync(Arg.Any<Guid>(), true, Arg.Any<CancellationToken>())
            .Returns(Result.Failure(error, ErrorType.Validation));

        var response = await _client.SendAsync(Request(HttpMethod.Put, CanManage(), new { isEnabled = true }));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<Dictionary<string, object?>>();
        Assert.Equal(code, problem?["code"]?.ToString());
    }

    [Fact]
    public async Task ConfigureAndTest_RevokedManagementCannotRepeatEitherAction()
    {
        _factory.AssistantSettingsService.ConfigureAsync(Arg.Any<Guid>(), Arg.Any<AssistantConfigurationInput>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());
        _factory.AssistantService.AskAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>())
            .Returns(Result<AssistantAnswerOutput>.Success(new AssistantAnswerOutput("hidden", "test-model")));

        var actor = Guid.NewGuid();
        foreach (var granted in new[] { true, false })
        {
            var auth = TestAuth.WithUserAndPermissions(actor, granted ? AppPermissions.AssistantSettings.Manage : AppPermissions.Assistant.Use);
            using var configure = Request(HttpMethod.Put, auth, new { apiKey = "dummy-key" });
            configure.RequestUri = new Uri(Url + "/configuration", UriKind.Relative);
            using var test = Request(HttpMethod.Post, auth, new { question = "ignored" });
            test.RequestUri = new Uri(Url + "/test", UriKind.Relative);
            var expected = granted ? HttpStatusCode.NoContent : HttpStatusCode.Forbidden;
            Assert.Equal(expected, (await _client.SendAsync(configure)).StatusCode);
            var result = await _client.SendAsync(test);
            Assert.Equal(expected, result.StatusCode);
            Assert.DoesNotContain("hidden", await result.Content.ReadAsStringAsync());
        }
        await _factory.AssistantSettingsService.Received(1).ConfigureAsync(actor, Arg.Any<AssistantConfigurationInput>(), Arg.Any<CancellationToken>());
        await _factory.AssistantService.Received(1).AskAsync(Arg.Is<AssistantQuestionInput>(q => q.Question == "How do I open Settings?"), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Configure_InvalidFields_ReturnValidationErrorsBeforeService()
    {
        object?[] invalid = [null, new { }, new { apiKey = "dummy", revoke = true }, new { apiKey = " " },
            new { apiKey = new string('x', 4097) }, new { deploymentLimit = 1000001 }, new { userLimit = 0 },
            new { provider = "Gateway" }, new { revoke = true, useEnvironmentKey = true }];
        foreach (var body in invalid)
        {
            using var request = Request(HttpMethod.Put, CanManage(), body);
            request.Content ??= new StringContent(string.Empty, System.Text.Encoding.UTF8, "application/json");
            request.RequestUri = new Uri(Url + "/configuration", UriKind.Relative);
            var response = await _client.SendAsync(request);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var json = await response.Content.ReadAsStringAsync();
            Assert.Contains("validation_failed", json);
            Assert.Contains("\"errors\"", json);
            Assert.DoesNotContain("dummy", json);
        }
        await _factory.AssistantSettingsService.DidNotReceive().ConfigureAsync(Arg.Any<Guid>(), Arg.Any<AssistantConfigurationInput>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Configure_StaleRevision_ReturnsConflict()
    {
        _factory.AssistantSettingsService.ConfigureAsync(Arg.Any<Guid>(), Arg.Any<AssistantConfigurationInput>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.Assistant.ConfigurationConflict, ErrorType.Conflict));
        using var request = Request(HttpMethod.Put, CanManage(), new { revision = Guid.NewGuid(), userLimit = 3 });
        request.RequestUri = new Uri(Url + "/configuration", UriKind.Relative);
        await ProblemDetailsAssert.MatchesAsync(await _client.SendAsync(request), 409, ErrorMessages.Assistant.ConfigurationConflict);
    }
}
