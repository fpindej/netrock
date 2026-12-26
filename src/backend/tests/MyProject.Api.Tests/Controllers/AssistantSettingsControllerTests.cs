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
}
