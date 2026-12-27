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

namespace MyProject.Api.Tests.Routing.Workspaces;

/// <summary>Signed requests under PostgreSQL row security, with a fake provider and no real credentials.</summary>
public sealed class WorkspaceAssistantApiTests(WorkspaceAdmissionFactory factory) : IClassFixture<WorkspaceAdmissionFactory>
{
    [PostgresFact]
    public async Task WorkspaceAssistant_RequiresLiveGrantAndOriginalTab_ReservesOnlyTheSelectedWorkspace()
    {
        var user = await factory.CreateAccountAsync(operatorRole: true);
        var a = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Assistant.Use);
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
        Assert.False(status.ToolsEnabled);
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

        using var sent = await client.PostAsJsonAsync($"{path}/help", request);
        Assert.Equal(HttpStatusCode.OK, sent.StatusCode);
        Assert.Contains("Answer", await sent.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Single(provider.ReceivedCalls());
        Assert.Equal(2, await verify.Set<AssistantWorkspaceUsage>().CountAsync(x => x.TenantId == a.TenantId && x.Requests == 1));
        Assert.False(await verify.Set<AssistantWorkspaceUsage>().AnyAsync(x => x.TenantId == b.TenantId));

        await factory.WriteAsync(db => db.Remove(db.Set<WorkspaceRoleAssignment>().Single(x => x.TenantId == a.TenantId)));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"{path}/help", request)).StatusCode);
        Assert.Single(provider.ReceivedCalls());
    }
}
