using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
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

    [Theory]
    [InlineData("GET")]
    [InlineData("PUT")]
    [InlineData("DELETE")]
    public async Task PersonalKeys_RequireAssistantAccess(string method)
    {
        using var client = factory.CreateClient();
        var url = method == "DELETE" ? $"{Url}/{Guid.NewGuid()}" : Url;
        foreach (var permission in new[] { null, PersonalKeys, AppPermissions.AssistantSettings.Manage })
        {
            using var request = new HttpRequestMessage(new HttpMethod(method), url);
            if (permission is not null)
            {
                request.Headers.TryAddWithoutValidation("Authorization", TestAuth.WithPermissions(permission));
            }

            using var response = await client.SendAsync(request);
            Assert.Equal(permission is null ? HttpStatusCode.Unauthorized : HttpStatusCode.Forbidden, response.StatusCode);
        }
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
    public async Task DisabledWithoutEncryptionKey_DeniesSaveButAllowsRevocation()
    {
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Assistant:Enabled", "false");
            builder.UseSetting("Assistant:EncryptionKey", "");
        });
        var owner = Guid.NewGuid();
        var revision = Guid.NewGuid();
        using (var scope = host.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MyProjectDbContext>();
            db.Add(new AssistantPersonalKey
            {
                UserId = owner,
                Provider = "Default",
                Revision = revision,
                EncryptedKey = "unreadable"
            });
            await db.SaveChangesAsync();
        }

        using var client = host.CreateClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",
            TestAuth.WithUserAndPermissions(owner, Use, PersonalKeys));
        var list = await client.GetFromJsonAsync<JsonElement>(Url);
        Assert.False(list.GetProperty("allowed").GetBoolean());
        Assert.False(Assert.Single(list.GetProperty("keys").EnumerateArray()).GetProperty("usable").GetBoolean());
        var input = new { provider = "Default", apiKey = TestKey, revision };
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync(Url, input)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Url}/{revision}")).StatusCode);
    }

    [Fact]
    public async Task Keys_OnlyOwnerCanListAndRemove_NoSecretReturned()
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
            db.Add(new AssistantSetting { Id = AssistantSetting.SingletonId, IsEnabled = true });
            await db.SaveChangesAsync();
        }

        var ownerId = Guid.NewGuid();
        using var owner = host.CreateClient();
        owner.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",
            TestAuth.WithUserAndPermissions(ownerId, Use, PersonalKeys));
        using var other = host.CreateClient();
        other.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",
            TestAuth.WithUserAndPermissions(Guid.NewGuid(), Use, PersonalKeys));

        var input = new { provider = "Default", apiKey = TestKey, revision = Guid.Empty };
        using var save = await owner.PutAsJsonAsync(Url, input);
        Assert.Equal(HttpStatusCode.NoContent, save.StatusCode);
        using var response = await owner.GetAsync(Url);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(TestKey, body);
        Assert.DoesNotContain("encrypted", body, StringComparison.OrdinalIgnoreCase);
        var list = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.True(list.GetProperty("allowed").GetBoolean());
        var key = Assert.Single(list.GetProperty("keys").EnumerateArray());
        Assert.True(key.GetProperty("usable").GetBoolean());
        Assert.Equal("Default", key.GetProperty("provider").GetString());
        var revision = key.GetProperty("revision").GetGuid();

        Assert.Empty((await other.GetFromJsonAsync<JsonElement>(Url)).GetProperty("keys").EnumerateArray());
        Assert.Equal(HttpStatusCode.Conflict, (await other.DeleteAsync($"{Url}/{revision}")).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await owner.PutAsJsonAsync(Url, input)).StatusCode);
        using var removalOnly = host.CreateClient();
        removalOnly.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",
            TestAuth.WithUserAndPermissions(ownerId, Use));
        var inventory = await removalOnly.GetFromJsonAsync<JsonElement>(Url);
        Assert.False(inventory.GetProperty("allowed").GetBoolean());
        var retained = Assert.Single(inventory.GetProperty("keys").EnumerateArray());
        Assert.Equal(revision, retained.GetProperty("revision").GetGuid());
        Assert.False(retained.GetProperty("usable").GetBoolean());
        using var rotate = await removalOnly.PutAsJsonAsync(Url, input with { revision = revision });
        Assert.Equal(HttpStatusCode.Forbidden, rotate.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await removalOnly.DeleteAsync($"{Url}/{revision}")).StatusCode);
        Assert.Empty((await owner.GetFromJsonAsync<JsonElement>(Url)).GetProperty("keys").EnumerateArray());
    }
}
