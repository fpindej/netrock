using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Api.Tests.Controllers;

/// <summary>
/// Runs the real settings service against the test host, so server policy, the runtime switch and the
/// personal key endpoints are checked together.
/// </summary>
public class AssistantPersonalKeySwitchTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string AdminUrl = "/api/v1/admin/assistant";
    private const string KeysUrl = "/api/v1/assistant/personal-keys";
    private const string TestKey = "sk-private-switch-key";
    private readonly CustomWebApplicationFactory _factory;

    public AssistantPersonalKeySwitchTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _factory.ResetMocks();
    }

    private WebApplicationFactory<Program> Host(string? allow, string? optIn) => _factory.WithWebHostBuilder(builder =>
    {
        builder.UseSetting("Assistant:Enabled", "true");
        builder.UseSetting("Assistant:EncryptionKey", Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)));
        builder.UseSetting("Assistant:Model", "approved-model");
        if (allow is not null)
        {
            builder.UseSetting("Assistant:AllowPersonalKeys", allow);
        }
        if (optIn is not null)
        {
            builder.UseSetting("Assistant:AllowPersonalKeyOptIn", optIn);
        }
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAssistantSettingsService>();
            services.AddScoped<IAssistantSettingsService, AssistantSettingsService>();
        });
    });

    private static async Task ResetAsync(WebApplicationFactory<Program> host)
    {
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<MyProjectDbContext>();
        db.RemoveRange(await db.Set<AssistantSetting>().ToListAsync());
        db.RemoveRange(await db.Set<AssistantPersonalKey>().ToListAsync());
        await db.SaveChangesAsync();
    }

    private static HttpClient Admin(WebApplicationFactory<Program> host)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",
            TestAuth.WithPermissions(AppPermissions.AssistantSettings.Manage));
        return client;
    }

    private static async Task<JsonElement> ConfigurationAsync(HttpClient admin) =>
        (await admin.GetFromJsonAsync<JsonElement>(AdminUrl)).GetProperty("configuration");

    private static async Task<HttpResponseMessage> SetAsync(HttpClient admin, bool enabled, Guid? revision = null) =>
        await admin.PutAsJsonAsync(AdminUrl + "/configuration", new
        {
            personalKeysEnabled = enabled,
            revision = revision ?? (await ConfigurationAsync(admin)).GetProperty("revision").GetGuid()
        });

    [Theory]
    [InlineData(null, null, false, false)]
    [InlineData(null, "false", false, false)]
    [InlineData("false", "true", false, false)]
    [InlineData("true", null, true, true)]
    [InlineData(null, "true", true, false)]
    public async Task ServerPolicy_DecidesWhetherAdminsCanTurnPersonalKeysOn(
        string? allow, string? optIn, bool canEnable, bool onByDefault)
    {
        await using var host = Host(allow, optIn);
        await ResetAsync(host);
        using var admin = Admin(host);

        var configuration = await ConfigurationAsync(admin);
        Assert.Equal(canEnable, configuration.GetProperty("canEnablePersonalKeys").GetBoolean());
        Assert.Equal(onByDefault, configuration.GetProperty("personalKeysEnabled").GetBoolean());

        using var turnOn = await SetAsync(admin, true);
        if (canEnable)
        {
            Assert.Equal(HttpStatusCode.NoContent, turnOn.StatusCode);
            Assert.True((await ConfigurationAsync(admin)).GetProperty("personalKeysEnabled").GetBoolean());
        }
        else
        {
            await ProblemDetailsAssert.MatchesAsync(turnOn, 400, ErrorMessages.Assistant.InvalidConfiguration);
            Assert.False((await ConfigurationAsync(admin)).GetProperty("personalKeysEnabled").GetBoolean());
        }

        using var turnOff = await SetAsync(admin, false);
        Assert.Equal(HttpStatusCode.NoContent, turnOff.StatusCode);
        Assert.False((await ConfigurationAsync(admin)).GetProperty("personalKeysEnabled").GetBoolean());
    }

    [Fact]
    public async Task StaleRevision_ReturnsConflictAndKeepsTheSwitch()
    {
        await using var host = Host("true", null);
        await ResetAsync(host);
        using var admin = Admin(host);
        var reviewed = (await ConfigurationAsync(admin)).GetProperty("revision").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await SetAsync(admin, false, reviewed)).StatusCode);

        using var stale = await SetAsync(admin, true, reviewed);

        await ProblemDetailsAssert.MatchesAsync(stale, 409, ErrorMessages.Assistant.ConfigurationConflict);
        Assert.False((await ConfigurationAsync(admin)).GetProperty("personalKeysEnabled").GetBoolean());
    }

    [Fact]
    public async Task PersonalOnlyDeployment_OffKeepsKeysForRemovalAndOnRestoresThem()
    {
        await using var host = Host("true", null);
        await ResetAsync(host);
        using var admin = Admin(host);
        Assert.False((await ConfigurationAsync(admin)).GetProperty("hasKey").GetBoolean());
        Assert.Equal(HttpStatusCode.NoContent,
            (await admin.PutAsJsonAsync(AdminUrl, new { isEnabled = true })).StatusCode);
        var ownerId = Guid.NewGuid();
        using var owner = host.CreateClient();
        owner.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",
            TestAuth.WithUserAndPermissions(ownerId, AppPermissions.Assistant.Use, AppPermissions.Assistant.PersonalKeys));
        Assert.Equal(HttpStatusCode.NoContent,
            (await owner.PutAsJsonAsync(KeysUrl, new { provider = "Default", apiKey = TestKey, revision = Guid.Empty })).StatusCode);
        var revision = Assert.Single((await owner.GetFromJsonAsync<JsonElement>(KeysUrl))
            .GetProperty("keys").EnumerateArray()).GetProperty("revision").GetGuid();

        Assert.Equal(HttpStatusCode.NoContent, (await SetAsync(admin, false)).StatusCode);
        var settings = await admin.GetFromJsonAsync<JsonElement>(AdminUrl);
        Assert.Equal("NotConfigured", settings.GetProperty("availability").GetString());
        var inventory = await owner.GetFromJsonAsync<JsonElement>(KeysUrl);
        Assert.False(inventory.GetProperty("allowed").GetBoolean());
        var retained = Assert.Single(inventory.GetProperty("keys").EnumerateArray());
        Assert.Equal(revision, retained.GetProperty("revision").GetGuid());
        Assert.False(retained.GetProperty("usable").GetBoolean());
        Assert.Equal(HttpStatusCode.NotFound,
            (await owner.PutAsJsonAsync(KeysUrl, new { provider = "Default", apiKey = TestKey, revision })).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await SetAsync(admin, true)).StatusCode);
        Assert.Equal("Available", (await admin.GetFromJsonAsync<JsonElement>(AdminUrl)).GetProperty("availability").GetString());
        var restored = Assert.Single((await owner.GetFromJsonAsync<JsonElement>(KeysUrl)).GetProperty("keys").EnumerateArray());
        Assert.True(restored.GetProperty("usable").GetBoolean());

        Assert.Equal(HttpStatusCode.NoContent, (await SetAsync(admin, false)).StatusCode);
        using var removalOnly = host.CreateClient();
        removalOnly.DefaultRequestHeaders.TryAddWithoutValidation("Authorization",
            TestAuth.WithUserAndPermissions(ownerId, AppPermissions.Assistant.Use));
        Assert.Equal(HttpStatusCode.NoContent, (await removalOnly.DeleteAsync($"{KeysUrl}/{revision}")).StatusCode);
        Assert.Empty((await owner.GetFromJsonAsync<JsonElement>(KeysUrl)).GetProperty("keys").EnumerateArray());
    }
}
