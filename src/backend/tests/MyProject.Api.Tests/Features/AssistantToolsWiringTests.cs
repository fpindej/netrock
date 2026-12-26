using System.Net;
using System.Net.Http.Json;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Identity.Constants;

namespace MyProject.Api.Tests.Features;

/// <summary>
/// Resolves the real tool service from the host with the default configuration, so the registration is proven and
/// every tool stays off until the environment opts in.
/// </summary>
public class AssistantToolsWiringTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    private const string JobId = "expired-refresh-token-cleanup";
    private static readonly string Token = new('A', 43);

    private static readonly string[] AllPermissions =
    [
        AppPermissions.Assistant.Use, AppPermissions.Assistant.Tools, AppPermissions.Assistant.Actions,
        AppPermissions.Jobs.View, AppPermissions.Jobs.Manage
    ];

    public static TheoryData<string, string, string?> ToolRequests => new()
    {
        { "GET", "/api/v1/assistant/tools/jobs", null },
        { "GET", $"/api/v1/assistant/tools/jobs/{JobId}", null },
        { "POST", $"/api/v1/assistant/tools/jobs/{JobId}/proposals", """{"operation":"Pause"}""" },
        { "POST", "/api/v1/assistant/tools/actions/confirm", $$"""{"approvalToken":"{{Token}}","operation":"Pause","jobId":"{{JobId}}"}""" }
    };

    [Theory]
    [MemberData(nameof(ToolRequests))]
    public async Task Tools_DefaultConfiguration_AreNotAvailable(string method, string url, string? body)
    {
        factory.ResetMocks();
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        request.Headers.TryAddWithoutValidation("Authorization", TestAuth.WithPermissions(AllPermissions));
        if (body is not null)
        {
            request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");
        }

        var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var problem = await response.Content.ReadFromJsonAsync<Dictionary<string, object?>>();
        Assert.Equal("assistant_not_available", problem?["code"]?.ToString());
        await factory.JobManagementService.DidNotReceiveWithAnyArgs().GetRecurringJobsAsync();
    }
}
