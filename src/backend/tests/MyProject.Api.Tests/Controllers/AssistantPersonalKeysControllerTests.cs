using System.Net;
using System.Net.Http.Json;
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
    private const string TestKey = "sk-private-test-key";
    private const string Use = AppPermissions.Assistant.Use;
    private const string PersonalKeys = AppPermissions.Assistant.PersonalKeys;

    [Fact]
    public async Task Save_RequiresAssistantAccess()
    {
        using var client = factory.CreateClient();
        foreach (var permission in new[] { null, Use, PersonalKeys, AppPermissions.AssistantSettings.Manage })
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, Url)
            {
                Content = JsonContent.Create(new { provider = "Default", apiKey = TestKey, revision = Guid.Empty })
            };
            if (permission is not null)
            {
                request.Headers.TryAddWithoutValidation("Authorization", TestAuth.WithPermissions(permission));
            }

            using var response = await client.SendAsync(request);
            Assert.Equal(permission is null ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden, response.StatusCode);
        }
    }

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

    [Fact]
    public async Task Save_InvalidInput_DoesNotReflectSecret()
    {
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", TestAuth.WithPermissions(Use, PersonalKeys));
        using var response = await client.PutAsJsonAsync(Url, new
        {
            provider = "Default",
            apiKey = TestKey + "\n",
            revision = Guid.Empty
        });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(TestKey, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Save_DisabledAssistant_IsUnavailableForAPermittedOwner()
    {
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Assistant:Enabled", "false");
            builder.UseSetting("Assistant:EncryptionKey", "");
        });
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",
            TestAuth.WithUserAndPermissions(Guid.NewGuid(), Use, PersonalKeys));
        using var save = await client.PutAsJsonAsync(Url, new { provider = "Default", apiKey = TestKey, revision = Guid.Empty });
        await ProblemDetailsAssert.HasCodeAsync(save, 404, "assistant_not_available");
    }

    [Fact]
    public async Task Save_SecondCreateOrStaleRevision_Conflicts()
    {
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Assistant:Enabled", "true");
            builder.UseSetting("Assistant:AllowPersonalKeys", "true");
            builder.UseSetting("Assistant:EncryptionKey", Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
            builder.UseSetting("Assistant:Model", "approved-model");
        });
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MyProjectDbContext>();
            if (await db.Set<AssistantSetting>().FindAsync(AssistantSetting.SingletonId) is { } setting)
            {
                setting.IsEnabled = true;
            }
            else
            {
                db.Add(new AssistantSetting { Id = AssistantSetting.SingletonId, IsEnabled = true });
            }
            await db.SaveChangesAsync();
        }

        var owner = Guid.NewGuid();
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", TestAuth.WithUserAndPermissions(owner, Use, PersonalKeys));
        var input = new { provider = "Default", apiKey = TestKey, revision = Guid.Empty };
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync(Url, input)).StatusCode);
        await ProblemDetailsAssert.HasCodeAsync(await client.PutAsJsonAsync(Url, input), 409, "assistant_configuration_conflict");
        await ProblemDetailsAssert.HasCodeAsync(await client.PutAsJsonAsync(Url, input with { revision = Guid.NewGuid() }), 409,
            "assistant_configuration_conflict");
    }
}
