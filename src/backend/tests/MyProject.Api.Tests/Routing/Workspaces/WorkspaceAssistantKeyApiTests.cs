using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.WebApi.Features.Assistant.Dtos.WorkspaceKeys;

namespace MyProject.Api.Tests.Routing.Workspaces;

/// <summary>Owner operations use signed sessions and restricted PostgreSQL connections. No provider is contacted.</summary>
public sealed class WorkspaceAssistantKeyApiTests(WorkspaceAdmissionFactory factory) : IClassFixture<WorkspaceAdmissionFactory>
{
    [PostgresFact]
    public async Task Keys_OnlyLiveOwnerCanChangeObservedRevision_RevocationSurvivesDisabledCatalog()
    {
        var owner = await factory.CreateAccountAsync();
        var admin = await factory.CreateAccountAsync(operatorRole: true);
        var a = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Assistant.Use);
        var b = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var membership = await factory.JoinAsync(a.TenantId, owner.UserId);
        var other = await factory.JoinAsync(b.TenantId, owner.UserId);
        await factory.WriteAsync(db => db.Set<WorkspaceMembership>().Single(x => x.Id == membership).IsOwner = true);

        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton<IOptions<AssistantOptions>>(Options.Create(new AssistantOptions
            {
                Enabled = true,
                AllowWorkspaceKeys = true,
                Model = "sample",
                EncryptionKey = new string('x', 64)
            }))));
        using var client = host.CreateClient();
        using var outsider = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", owner.Token);
        outsider.DefaultRequestHeaders.Authorization = new("Bearer", admin.Token);
        var path = $"/api/v1/t/{a.TenantId}/assistant/workspace-keys";
        var denied = $"/api/v1/t/{b.TenantId}/assistant/workspace-keys";
        var add = new
        {
            expectedMembershipId = membership,
            expectedRevision = Guid.Empty,
            provider = "Default",
            revoke = false,
            apiKey = "synthetic-only"
        };
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.PutAsJsonAsync(path, add)).StatusCode);
        var peer = await factory.JoinAsync(a.TenantId, admin.UserId, a.RoleId);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.PutAsJsonAsync(path, add with { expectedMembershipId = peer })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(denied)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(path, add with { expectedMembershipId = other })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(path, add with { provider = "Unknown" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync(path, add with { revoke = true })).StatusCode);
        using var invalid = await client.PutAsJsonAsync(path, add with { apiKey = add.apiKey + "\r\n" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.DoesNotContain(add.apiKey, await invalid.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        async Task<AssistantWorkspaceKeyResponse> ReadAsync(HttpClient caller)
        {
            using var response = await caller.GetAsync(path);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.DoesNotContain(add.apiKey, await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
            var result = await response.Content.ReadFromJsonAsync<AssistantWorkspaceKeysResponse>();
            Assert.Equal(membership, result!.MembershipId);
            return Assert.Single(result.Providers);
        }

        Assert.False((await ReadAsync(client)).HasKey);
        using var unverified = await client.PutAsJsonAsync(path, add);
        Assert.Equal(HttpStatusCode.Forbidden, unverified.StatusCode);
        Assert.Contains("workspace_sign_in_required", await unverified.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        client.DefaultRequestHeaders.Authorization = new("Bearer", (await factory.SignInAsync(owner.UserId, TimeSpan.Zero)).Token);
        var writes = await Task.WhenAll(client.PutAsJsonAsync(path, add), client.PutAsJsonAsync(path, add));
        Assert.Equal([HttpStatusCode.NoContent, HttpStatusCode.Conflict], writes.Select(x => x.StatusCode).Order());
        var first = await ReadAsync(client);
        Assert.True(first.Usable);
        Assert.NotEqual(Guid.Empty, first.Revision);
        await using var verify = factory.CreateAdminContext();
        var stored = await verify.Set<AssistantWorkspaceKey>().AsNoTracking().SingleAsync();
        Assert.Equal(a.TenantId, stored.TenantId);
        Assert.DoesNotContain(add.apiKey, stored.EncryptedKey!, StringComparison.Ordinal);
        var replace = add with { expectedRevision = first.Revision, apiKey = "replacement-only" };
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync(path, replace)).StatusCode);
        var second = await ReadAsync(client);
        Assert.NotEqual(first.Revision, second.Revision);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(path, replace)).StatusCode);
        var revoke = new { add.expectedMembershipId, add.provider, revoke = true, expectedRevision = second.Revision };
        using var disabled = factory.CreateClient();
        disabled.DefaultRequestHeaders.Authorization = new("Bearer", owner.Token);
        Assert.False((await ReadAsync(disabled)).CanSave);
        Assert.Equal(HttpStatusCode.BadRequest, (await disabled.PutAsJsonAsync(path, add)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await disabled.PutAsJsonAsync(path, revoke with { expectedRevision = first.Revision })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await disabled.PutAsJsonAsync(path, revoke)).StatusCode);
        Assert.Null((await verify.Set<AssistantWorkspaceKey>().AsNoTracking().SingleAsync()).EncryptedKey);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync(path, add)).StatusCode);
        var removed = await ReadAsync(client);
        Assert.False(removed.HasKey);
        Assert.NotEqual(second.Revision, removed.Revision);
        Assert.Equal(["assistant_key.added", "assistant_key.replaced", "assistant_key.revoked"],
            await verify.Set<WorkspaceAuditEvent>().Where(x => x.TenantId == a.TenantId && x.ActorMembershipId == membership)
                .OrderBy(x => x.Action).Select(x => x.Action).ToListAsync());
        Assert.False(await verify.Set<AssistantUsage>().AnyAsync());
        await factory.WriteAsync(db => db.Set<WorkspaceMembership>().Single(x => x.Id == membership).IsOwner = false);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync(path, add with { expectedRevision = removed.Revision })).StatusCode);
    }
}
