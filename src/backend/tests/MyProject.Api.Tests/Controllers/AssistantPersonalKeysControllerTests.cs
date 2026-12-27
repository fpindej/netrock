using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Api.Tests.Controllers;

public class AssistantPersonalKeysControllerTests(CustomWebApplicationFactory factory)
    : IClassFixture<CustomWebApplicationFactory>
{
    private const string Url = "/api/v1/assistant/personal-keys";
    private const string Use = AppPermissions.Assistant.Use;
    private const string PersonalKeys = AppPermissions.Assistant.PersonalKeys;

    [Theory]
    [InlineData("GET")]
    [InlineData("DELETE")]
    public async Task ListAndRemove_WithoutSignedSession_AreUnavailableEvenWithEveryPermission(string method)
    {
        // Only the JWT session validation establishes the account. Other schemes never stand in for it.
        var owner = Guid.NewGuid();
        var revision = Guid.NewGuid();
        using (var scope = factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MyProjectDbContext>();
            db.Add(new AssistantPersonalKey { UserId = owner, Provider = "Default", Revision = revision, EncryptedKey = "unreadable" });
            await db.SaveChangesAsync();
        }

        using var client = factory.CreateClient();
        var url = method == "DELETE" ? $"{Url}/{revision}" : Url;
        using (var anonymous = new HttpRequestMessage(new HttpMethod(method), url))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(anonymous)).StatusCode);
        }

        using var request = new HttpRequestMessage(new HttpMethod(method), url);
        request.Headers.TryAddWithoutValidation("Authorization", TestAuth.WithUserAndPermissions(owner, Use, PersonalKeys));
        await ProblemDetailsAssert.HasCodeAsync(await client.SendAsync(request), 404, "assistant_not_available");
        using var check = factory.Services.CreateScope();
        Assert.True(await check.ServiceProvider.GetRequiredService<MyProjectDbContext>()
            .Set<AssistantPersonalKey>().AnyAsync(x => x.Revision == revision));
    }
}
