using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using MyProject.Api.Tests.Fixtures;
using MyProject.Api.Tests.Routing.Workspaces;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Api.Tests.Controllers;

/// <summary>
/// Listing and removal of personal keys as account operations, under signed access tokens and real session
/// validation. With PostgreSQL configured, the app runs as the restricted runtime login.
/// </summary>
public sealed class AssistantPersonalKeyAccountTests(WorkspaceAdmissionFactory factory)
    : IClassFixture<WorkspaceAdmissionFactory>
{
    private const string Url = "/api/v1/assistant/personal-keys";
    private const string TestKey = "sk-private-account-key";

    [Fact]
    public async Task OwnerWithoutPermissionsOrMemberships_ListsMetadataAndRemovesExactRevision()
    {
        await using var host = await EnabledHostAsync();
        var (ownerId, token) = await CreateKeyOwnerAsync();
        using var owner = SignedIn(host, token);
        var revision = await SaveAsync(host, ownerId);
        // Listing is an account action, so it carries no global permission even while the owner holds the grant.
        Assert.False(Assert.Single(await KeysAsync(owner)).GetProperty("usable").GetBoolean());

        // Lose every grant. The account has no workspace membership.
        await factory.WriteAsync(db => db.Remove(db.Set<IdentityUserRole<Guid>>().Single(r => r.UserId == ownerId)));
        var (_, plain) = await factory.SignInAsync(ownerId, proofAge: null);
        using var client = SignedIn(host, plain);

        using var response = await client.GetAsync(Url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(TestKey, body);
        Assert.DoesNotContain("encrypted", body, StringComparison.OrdinalIgnoreCase);
        var list = JsonSerializer.Deserialize<JsonElement>(body);
        Assert.False(list.GetProperty("allowed").GetBoolean());
        var key = Assert.Single(list.GetProperty("keys").EnumerateArray());
        Assert.Equal(("Default", revision, false),
            (key.GetProperty("provider").GetString(), key.GetProperty("revision").GetGuid(), key.GetProperty("usable").GetBoolean()));

        await ProblemDetailsAssert.HasCodeAsync(await client.DeleteAsync($"{Url}/{Guid.NewGuid()}"), 409,
            "assistant_configuration_conflict");
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Url}/{revision}")).StatusCode);
        await ProblemDetailsAssert.HasCodeAsync(await client.DeleteAsync($"{Url}/{revision}"), 409,
            "assistant_configuration_conflict");
        Assert.Empty(await KeysAsync(client));
    }

    [Fact]
    public async Task AnotherAccount_EvenAPlatformOperator_CannotSeeOrRemoveTheKey()
    {
        await using var host = await EnabledHostAsync();
        var (ownerId, token) = await CreateKeyOwnerAsync();
        using var owner = SignedIn(host, token);
        var revision = await SaveAsync(host, ownerId);
        var stranger = await factory.CreateAccountAsync();
        var operatorAccount = await factory.CreateAccountAsync(operatorRole: true);

        foreach (var other in new[] { stranger.Token, operatorAccount.Token })
        {
            using var client = SignedIn(host, other);
            Assert.Empty(await KeysAsync(client));
            await ProblemDetailsAssert.HasCodeAsync(await client.DeleteAsync($"{Url}/{revision}"), 409,
                "assistant_configuration_conflict");
        }

        Assert.Equal(revision, Assert.Single(await KeysAsync(owner)).GetProperty("revision").GetGuid());
    }

    [Fact]
    public async Task RotatedRevision_IsStaleAndOnlyTheCurrentOneIsRemoved()
    {
        await using var host = await EnabledHostAsync();
        var (ownerId, token) = await CreateKeyOwnerAsync();
        using var owner = SignedIn(host, token);
        var first = await SaveAsync(host, ownerId);
        Assert.Equal(first, Assert.Single(await KeysAsync(owner)).GetProperty("revision").GetGuid());
        var current = await SaveAsync(host, ownerId);

        await ProblemDetailsAssert.HasCodeAsync(await owner.DeleteAsync($"{Url}/{first}"), 409,
            "assistant_configuration_conflict");
        Assert.Equal(current, Assert.Single(await KeysAsync(owner)).GetProperty("revision").GetGuid());
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync($"{Url}/{current}")).StatusCode);
        Assert.Empty(await KeysAsync(owner));
    }

    [Fact]
    public async Task DisabledAssistantWithoutEncryptionKey_StillListsAndRemoves()
    {
        await using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Assistant:Enabled", "false");
            builder.UseSetting("Assistant:EncryptionKey", "");
        });
        var account = await factory.CreateAccountAsync();
        var revision = await SeedUnreadableKeyAsync(host, account.UserId);
        using var client = SignedIn(host, account.Token);

        var list = await client.GetFromJsonAsync<JsonElement>(Url);
        Assert.False(list.GetProperty("allowed").GetBoolean());
        Assert.False(Assert.Single(list.GetProperty("keys").EnumerateArray()).GetProperty("usable").GetBoolean());
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Url}/{revision}")).StatusCode);
        Assert.Empty(await KeysAsync(client));
    }

    [Theory]
    [InlineData("session")]
    [InlineData("stamp")]
    [InlineData("deleted")]
    public async Task RevokedSession_IsRejectedAndKeepsTheKey(string revocation)
    {
        await using var host = factory.WithWebHostBuilder(_ => { });
        var account = await factory.CreateAccountAsync();
        var revision = await SeedUnreadableKeyAsync(host, account.UserId);
        var now = TimeProvider.System.GetUtcNow().UtcDateTime;
        await factory.WriteAsync(db =>
        {
            var session = db.Set<UserSession>().Single(s => s.Id == account.SessionId);
            switch (revocation)
            {
                case "session":
                    session.RevokedAt = now;
                    break;
                case "stamp":
                    db.Users.Single(u => u.Id == account.UserId).SecurityStamp = Guid.NewGuid().ToString();
                    break;
                default:
                    db.Remove(session);
                    break;
            }
        });

        using var client = SignedIn(host, account.Token);
        await ProblemDetailsAssert.HasCodeAsync(await client.GetAsync(Url), 401, "auth_not_authenticated");
        await ProblemDetailsAssert.HasCodeAsync(await client.DeleteAsync($"{Url}/{revision}"), 401, "auth_not_authenticated");

        var (_, fresh) = await factory.SignInAsync(account.UserId, proofAge: null);
        using var restored = SignedIn(host, fresh);
        Assert.Equal(revision, Assert.Single(await KeysAsync(restored)).GetProperty("revision").GetGuid());
    }

    [Theory]
    [InlineData("?tenantId=00000000-0000-0000-0000-000000000001", null)]
    [InlineData("?workspaceId=00000000-0000-0000-0000-000000000001", null)]
    [InlineData("", "X-Tenant-Id")]
    [InlineData("", "X-Workspace-Id")]
    public async Task CompetingWorkspaceSelector_IsRejectedForMembersAndKeepsTheKey(string query, string? header)
    {
        await using var host = factory.WithWebHostBuilder(_ => { });
        var account = await factory.CreateAccountAsync();
        var workspace = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View);
        await factory.JoinAsync(workspace.TenantId, account.UserId, workspace.RoleId);
        var revision = await SeedUnreadableKeyAsync(host, account.UserId);
        using var client = SignedIn(host, account.Token);

        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Delete })
        {
            using var request = new HttpRequestMessage(method, (method == HttpMethod.Get ? Url : $"{Url}/{revision}") + query);
            if (header is not null)
            {
                request.Headers.Add(header, workspace.TenantId.ToString());
            }

            await ProblemDetailsAssert.HasCodeAsync(await client.SendAsync(request), 400, "bad_request");
        }

        using var withBody = new HttpRequestMessage(HttpMethod.Delete, $"{Url}/{revision}")
        {
            Content = JsonContent.Create(new { tenantId = workspace.TenantId })
        };
        await ProblemDetailsAssert.HasCodeAsync(await client.SendAsync(withBody), 400, "bad_request");
        Assert.Equal(revision, Assert.Single(await KeysAsync(client)).GetProperty("revision").GetGuid());
    }

    [PostgresFact]
    public async Task WorkspaceSave_ChecksLocalPermissionsOriginalMembershipAndPolicy_AccountCanStillRevoke()
    {
        await using var host = await EnabledHostAsync();
        var user = await factory.CreateAccountAsync(operatorRole: false);
        var a = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Assistant.Use,
            AppPermissions.Assistant.PersonalKeys);
        var b = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Assistant.Use);
        var member = await factory.JoinAsync(a.TenantId, user.UserId, a.RoleId);
        var other = await factory.JoinAsync(b.TenantId, user.UserId, b.RoleId);
        using var client = SignedIn(host, user.Token);
        var path = $"/api/v1/t/{a.TenantId}/assistant/personal-keys";
        var denied = $"/api/v1/t/{b.TenantId}/assistant/personal-keys";
        var request = new { provider = "Default", apiKey = TestKey, revision = Guid.Empty, expectedMembershipId = member };
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(denied)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(denied, request with { expectedMembershipId = other })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync(path, request with { expectedMembershipId = other })).StatusCode);
        var invalid = await client.PutAsJsonAsync(path, request with { apiKey = TestKey + " invalid" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.DoesNotContain(TestKey, await invalid.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Empty(await KeysAsync(client));
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync(path, request)).StatusCode);

        // The save seals the key at rest and audits only the provider and the change.
        List<string> stored = [];
        await factory.WriteAsync(db => stored = db.Set<AssistantPersonalKey>().Where(x => x.UserId == user.UserId)
            .Select(x => x.EncryptedKey).ToList());
        Assert.DoesNotContain(TestKey, Assert.Single(stored), StringComparison.Ordinal);
        Assert.Contains(factory.AuditService.ReceivedCalls(), call => call.GetArguments().OfType<string>()
            .Any(argument => argument.Contains("\"credential\":\"added\"", StringComparison.Ordinal)));
        Assert.All(factory.AuditService.ReceivedCalls().SelectMany(call => call.GetArguments().OfType<string>()),
            argument => Assert.DoesNotContain(TestKey, argument, StringComparison.Ordinal));
        var response = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.DoesNotContain(TestKey, response.ToString(), StringComparison.Ordinal);
        var key = Assert.Single(response.GetProperty("keys").EnumerateArray());
        Assert.True(key.GetProperty("usable").GetBoolean());
        var revision = key.GetProperty("revision").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(path, request)).StatusCode);
        var rotate = request with { revision = revision, apiKey = "another-test-key" };
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync(path, rotate)).StatusCode);
        var current = Assert.Single(await KeysAsync(client)).GetProperty("revision").GetGuid();
        Assert.NotEqual(revision, current);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(path, rotate)).StatusCode);

        // The deployment switch also gates a workspace save, even with every local grant and the policy on.
        await WriteAsync(host, db => db.Set<AssistantSetting>().Find(AssistantSetting.SingletonId)!.PersonalKeysEnabled = false);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync(path, rotate with { revision = current })).StatusCode);
        Assert.Equal(current, Assert.Single(await KeysAsync(client)).GetProperty("revision").GetGuid());
        await WriteAsync(host, db => db.Set<AssistantSetting>().Find(AssistantSetting.SingletonId)!.PersonalKeysEnabled = null);

        await factory.WriteAsync(db => db.Add(new AssistantWorkspacePolicy
        {
            TenantId = a.TenantId,
            Revision = Guid.NewGuid(),
            IsEnabled = true,
            PersonalKeysEnabled = false
        }));
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync(path, rotate with { revision = current })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"{Url}/{current}")).StatusCode);
        Assert.Empty(await KeysAsync(client));
    }

    private async Task<WebApplicationFactory<Program>> EnabledHostAsync()
    {
        var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Assistant:Enabled", "true");
            builder.UseSetting("Assistant:AllowPersonalKeys", "true");
            builder.UseSetting("Assistant:EncryptionKey", Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)));
            builder.UseSetting("Assistant:Model", "approved-model");
        });
        await WriteAsync(host, db =>
        {
            if (db.Set<AssistantSetting>().Find(AssistantSetting.SingletonId) is { } setting)
            {
                setting.IsEnabled = true;
            }
            else
            {
                db.Add(new AssistantSetting { Id = AssistantSetting.SingletonId, IsEnabled = true });
            }
        });
        return host;
    }

    private async Task<(Guid UserId, string Token)> CreateKeyOwnerAsync()
    {
        var (userId, _, token) = await factory.CreateAccountWithGrantsAsync(
            AppPermissions.Assistant.Use, AppPermissions.Assistant.PersonalKeys);
        return (userId, token);
    }

    private static async Task<Guid> SeedUnreadableKeyAsync(WebApplicationFactory<Program> host, Guid userId)
    {
        var revision = Guid.NewGuid();
        await WriteAsync(host, db => db.Add(new AssistantPersonalKey
        {
            UserId = userId,
            Provider = "Default",
            Revision = revision,
            EncryptedKey = "unreadable"
        }));
        return revision;
    }

    /// <summary>
    /// Writes assistant rows through the app's own runtime connection: they live in the fixture's default schema,
    /// which only that connection's search path resolves, and are not under row security.
    /// </summary>
    private static async Task WriteAsync(WebApplicationFactory<Program> host, Action<MyProjectDbContext> change)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MyProjectDbContext>();
        change(db);
        await db.SaveChangesAsync();
    }

    private static Task<Guid> SaveAsync(WebApplicationFactory<Program> host, Guid owner) =>
        AssistantPersonalKeySeed.SealedAsync(host, owner, TestKey);

    private static async Task<JsonElement[]> KeysAsync(HttpClient client) =>
        (await client.GetFromJsonAsync<JsonElement>(Url)).GetProperty("keys").EnumerateArray().ToArray();

    private static HttpClient SignedIn(WebApplicationFactory<Program> host, string token)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }
}
