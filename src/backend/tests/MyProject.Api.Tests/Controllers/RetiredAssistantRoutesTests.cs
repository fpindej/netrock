using System.Net;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Api.Tests.Controllers;

/// <summary>
/// The unscoped assistant routes are gone. A caller holding every permission they once required, or a platform
/// operator, reaches no assistant service, job service or key store through them.
/// </summary>
public sealed class RetiredAssistantRoutesTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string JobId = "expired-refresh-token-cleanup";
    private static readonly string Conversation = $"/api/v1/assistant/conversations/{Guid.NewGuid()}";
    private static readonly string Token = new('A', 43);

    private static readonly string[] FormerPermissions =
    [
        AppPermissions.Assistant.Use, AppPermissions.Assistant.History, AppPermissions.Assistant.PersonalKeys,
        AppPermissions.Assistant.Premium, AppPermissions.Assistant.Tools, AppPermissions.Assistant.Actions,
        AppPermissions.AssistantSettings.Manage, AppPermissions.Jobs.View, AppPermissions.Jobs.Manage
    ];

    private readonly CustomWebApplicationFactory _factory;

    public RetiredAssistantRoutesTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _factory.ResetMocks();
    }

    public static TheoryData<string, string, string?, HttpStatusCode> RetiredRoutes => new()
    {
        { "GET", "/api/v1/assistant/status", null, HttpStatusCode.NotFound },
        { "POST", "/api/v1/assistant/help", """{"question":"Help","locale":"en"}""", HttpStatusCode.NotFound },
        { "GET", "/api/v1/assistant/conversations", null, HttpStatusCode.NotFound },
        { "POST", "/api/v1/assistant/conversations", null, HttpStatusCode.NotFound },
        { "GET", Conversation, null, HttpStatusCode.NotFound },
        { "PATCH", Conversation, """{"title":"Renamed"}""", HttpStatusCode.NotFound },
        { "DELETE", Conversation, null, HttpStatusCode.NotFound },
        // Listing stays on this path as an account operation, so the retired save is a method the path no longer allows.
        { "PUT", "/api/v1/assistant/personal-keys",
            """{"provider":"Default","apiKey":"sk-retired-route","revision":"00000000-0000-0000-0000-000000000000"}""",
            HttpStatusCode.MethodNotAllowed },
        { "GET", "/api/v1/assistant/tools/jobs", null, HttpStatusCode.NotFound },
        { "GET", $"/api/v1/assistant/tools/jobs/{JobId}", null, HttpStatusCode.NotFound },
        { "POST", $"/api/v1/assistant/tools/jobs/{JobId}/proposals", """{"operation":"Pause"}""", HttpStatusCode.NotFound },
        { "POST", "/api/v1/assistant/tools/actions/confirm",
            $$"""{"approvalToken":"{{Token}}","operation":"Pause","jobId":"{{JobId}}"}""", HttpStatusCode.NotFound },
        { "POST", "/api/v1/assistant/tools/actions/cancel", $$"""{"approvalToken":"{{Token}}"}""", HttpStatusCode.NotFound }
    };

    [Theory]
    [MemberData(nameof(RetiredRoutes))]
    public async Task RetiredRoute_EveryFormerPermissionOrOperator_ReachesNoService(string method, string url, string? body,
        HttpStatusCode expected)
    {
        var account = Guid.NewGuid();
        using var client = _factory.CreateClient();
        foreach (var auth in new[] { TestAuth.WithUserAndPermissions(account, FormerPermissions), TestAuth.Superuser() })
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), url);
            request.Headers.TryAddWithoutValidation("Authorization", auth);
            if (body is not null)
            {
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }

            using var response = await client.SendAsync(request);

            Assert.Equal(expected, response.StatusCode);
        }

        Assert.Empty(_factory.AssistantService.ReceivedCalls());
        Assert.Empty(_factory.AssistantSettingsService.ReceivedCalls());
        Assert.Empty(_factory.JobManagementService.ReceivedCalls());
        Assert.Empty(_factory.AuditService.ReceivedCalls());
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyProjectDbContext>();
        Assert.False(await db.Set<AssistantPersonalKey>().AnyAsync(x => x.UserId == account));
        Assert.False(await db.Set<AssistantConversation>().AnyAsync(x => x.UserId == account));
        Assert.False(await db.Set<AssistantActionApproval>().AnyAsync(x => x.UserId == account));
    }
}
