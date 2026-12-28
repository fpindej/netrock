using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Features.Assistant;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Assistant.Services;
using Microsoft.Extensions.Options;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Shared;
using MyProject.WebApi.Features.Assistant.Dtos;
using MyProject.WebApi.Features.Workspaces.Dtos.AssistantPolicy;

namespace MyProject.Api.Tests.Routing.Workspaces;

/// <summary>Signed requests under PostgreSQL row security, with a fake provider and no real credentials.</summary>
public sealed class WorkspaceAssistantApiTests(WorkspaceAdmissionFactory factory) : IClassFixture<WorkspaceAdmissionFactory>
{
    [PostgresFact]
    public async Task OwnerPolicy_PreservesLocalHistoryPreferenceAcrossDeploymentSwitches()
    {
        var user = await factory.CreateAccountAsync();
        var workspace = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var member = await factory.JoinAsync(workspace.TenantId, user.UserId);
        await factory.WriteAsync(db => db.Set<WorkspaceMembership>().Single(m => m.Id == member).IsOwner = true);
        var path = $"/api/v1/t/{workspace.TenantId}/assistant/policy";

        foreach (var enabled in new[] { false, true })
        {
            await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
                services.AddSingleton<IOptions<AssistantHistoryOptions>>(Options.Create(new AssistantHistoryOptions { Enabled = enabled }))));
            using var client = host.CreateClient();
            client.DefaultRequestHeaders.Authorization = new("Bearer", user.Token);
            var policy = await client.GetFromJsonAsync<AssistantWorkspacePolicyResponse>(path);
            Assert.True(policy!.HistoryEnabled);
            Assert.Equal(enabled, policy.DeploymentHistoryEnabled);
            var update = new UpdateAssistantWorkspacePolicyRequest(member, policy.Revision, true, false, true, null, null);
            using var response = await client.PutAsJsonAsync(path, update);
            var saved = await response.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<AssistantWorkspacePolicyResponse>();
            Assert.True(saved!.HistoryEnabled);
            Assert.Equal(enabled, saved.DeploymentHistoryEnabled);
        }
    }

    [PostgresFact]
    public async Task WorkspaceAssistant_RequiresLiveGrantAndOriginalTab_ReservesOnlyTheSelectedWorkspace()
    {
        var user = await factory.CreateAccountAsync(operatorRole: true);
        var a = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Assistant.Use, AppPermissions.Assistant.History);
        var b = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var member = await factory.JoinAsync(a.TenantId, user.UserId, a.RoleId);
        var other = await factory.JoinAsync(b.TenantId, user.UserId, b.RoleId);
        await factory.WriteAsync(db => db.Add(new AssistantSetting
        {
            Id = AssistantSetting.SingletonId,
            IsEnabled = true,
            Revision = Guid.NewGuid(),
            ConnectionRevision = Guid.NewGuid(),
            UpdatedAt = DateTime.UtcNow
        }));
        var provider = Substitute.For<IAssistantProvider>();
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAssistantService>();
            services.RemoveAll<IAssistantSettingsService>();
            services.RemoveAll<IAssistantProvider>();
            services.AddScoped<IAssistantService, AssistantService>();
            services.AddScoped<IAssistantSettingsService, AssistantSettingsService>();
            services.RemoveAll<IAssistantHistoryService>();
            services.AddScoped<IAssistantHistoryService, WorkspaceAssistantHistoryService>();
            services.AddSingleton<IOptions<AssistantHistoryOptions>>(Options.Create(new AssistantHistoryOptions { Enabled = true }));
            services.AddSingleton(provider);
            services.AddSingleton<IOptions<AssistantOptions>>(Options.Create(new AssistantOptions
            {
                Enabled = true,
                ApiKey = "test-only",
                Model = "basic",
                EncryptionKey = new string('x', 64)
            }));
        }));
        provider.CompleteAsync(Arg.Any<AssistantPrompt>(), Arg.Any<CancellationToken>(),
                Arg.Any<Func<string, CancellationToken, Task>?>())
            .Returns(Result<AssistantCompletion>.Success(new("Answer", "basic") { Provider = "Default" }));

        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", user.Token);
        var path = $"/api/v1/t/{a.TenantId}/assistant";
        var denied = $"/api/v1/t/{b.TenantId}/assistant";
        var status = await client.GetFromJsonAsync<AssistantStatusResponse>($"{path}/status");
        Assert.True(status!.IsAvailable);
        Assert.Equal("basic", status.Model);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{denied}/status")).StatusCode);
        var request = new { question = "Help", locale = "en", provider = "Default", model = "basic", expectedMembershipId = member };
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"{denied}/help", request)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"{path}/help",
            request with { expectedMembershipId = other })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"{path}/help",
            request with { provider = "" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"{path}/help?tenantId={b.TenantId}", request)).StatusCode);
        await using var verify = factory.CreateAdminContext();
        Assert.False(await verify.Set<AssistantUsage>().AnyAsync());
        Assert.Empty(provider.ReceivedCalls());

        Assert.True(status.HistoryEnabled);
        var history = $"{path}/history/{member}";
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync($"{path}/history/{other}", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync($"{denied}/history/{other}", null)).StatusCode);
        using var created = await client.PostAsync(history, null);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var chat = (await created.Content.ReadFromJsonAsync<AssistantConversationResponse>())!;
        var detail = $"{history}/{chat.Id}";
        Assert.Equal(detail, created.Headers.Location!.OriginalString);
        Assert.True(created.Headers.CacheControl?.NoStore);
        Assert.Empty(chat.Turns);
        using var sent = await client.PostAsJsonAsync($"{path}/help", new
        {
            request.question,
            request.locale,
            request.provider,
            request.model,
            request.expectedMembershipId,
            conversationId = chat.Id
        });
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        Assert.Contains("Answer", await sent.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Single(provider.ReceivedCalls());
        Assert.Equal(2, await verify.Set<AssistantWorkspaceUsage>().CountAsync(x => x.TenantId == a.TenantId && x.Requests == 1));
        Assert.False(await verify.Set<AssistantWorkspaceUsage>().AnyAsync(x => x.TenantId == b.TenantId));

        Assert.Contains("Answer", await client.GetStringAsync(detail), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.PatchAsJsonAsync(detail, new { title = "Private chat" })).StatusCode);
        Assert.Contains("Private chat", await client.GetStringAsync(history), StringComparison.Ordinal);
        Assert.DoesNotContain("Private chat", (await verify.Set<WorkspaceConversation>().SingleAsync()).EncryptedMetadata,
            StringComparison.Ordinal);
        var peer = await factory.CreateAccountAsync();
        // Even a roleless owner with assistant history access cannot see someone else's chat.
        var peerMember = await factory.JoinAsync(a.TenantId, peer.UserId);
        await factory.WriteAsync(db => db.Set<WorkspaceMembership>().Single(m => m.Id == peerMember).IsOwner = true);
        using var outsider = host.CreateClient();
        outsider.DefaultRequestHeaders.Authorization = new("Bearer", peer.Token);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync(detail)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await outsider.DeleteAsync($"{path}/history/{peerMember}/{chat.Id}")).StatusCode);
        Assert.DoesNotContain("Private chat", await outsider.GetStringAsync($"{path}/history/{peerMember}"), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync(detail)).StatusCode);
        Assert.False(await verify.Set<WorkspaceExchange>().AnyAsync());
        Assert.False(await verify.Set<WorkspaceConversation>().AnyAsync());
        await factory.WriteAsync(db => db.Remove(db.Set<WorkspaceRoleAssignment>().Single(x => x.TenantId == a.TenantId && x.MembershipId == member)));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"{path}/help", request)).StatusCode);
        await factory.WriteAsync(db => db.Set<AssistantSetting>().Single().IsEnabled = false);
        Assert.False((await outsider.GetFromJsonAsync<AssistantStatusResponse>($"{path}/status"))!.IsAvailable);
        Assert.Single(provider.ReceivedCalls());
    }
}
