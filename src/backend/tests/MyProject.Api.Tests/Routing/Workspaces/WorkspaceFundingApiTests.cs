using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Assistant.Services;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Shared;
using MyProject.WebApi.Features.Assistant.Dtos;

namespace MyProject.Api.Tests.Routing.Workspaces;

/// <summary>Full signed workspace flows against PostgreSQL and a simulated provider.</summary>
public sealed class WorkspaceFundingApiTests(WorkspaceAdmissionFactory factory) : IClassFixture<WorkspaceAdmissionFactory>
{
    [PostgresFact]
    public async Task WorkspaceOnly_ConfirmedOwnerTestAndSavedChat_RejectPayerChangesAndStaleRevisions()
    {
        var owner = await factory.CreateAccountAsync();
        var peer = await factory.CreateAccountAsync(operatorRole: true);
        var space = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Assistant.Use,
            AppPermissions.Assistant.WorkspaceKeys, AppPermissions.Assistant.History);
        var member = await factory.JoinAsync(space.TenantId, owner.UserId);
        var other = await factory.JoinAsync(space.TenantId, peer.UserId, space.RoleId);
        await factory.WriteAsync(db =>
        {
            db.Set<WorkspaceMembership>().Single(x => x.Id == member).IsOwner = true;
            db.Add(new AssistantSetting
            {
                Id = AssistantSetting.SingletonId,
                IsEnabled = true,
                Revision = Guid.NewGuid(),
                ConnectionRevision = Guid.NewGuid(),
                UpdatedAt = TimeProvider.System.GetUtcNow().UtcDateTime
            });
        });
        var provider = Substitute.For<IAssistantProvider>();
        provider.CompleteAsync(Arg.Any<AssistantPrompt>(), Arg.Any<CancellationToken>(),
                Arg.Any<Func<string, CancellationToken, Task>?>())
            .Returns(Result<AssistantCompletion>.Success(new("Private answer", "basic") { Provider = "Default" }));
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddScoped<IAssistantService, AssistantService>();
            services.AddScoped<IAssistantSettingsService, AssistantSettingsService>();
            services.AddScoped<IAssistantHistoryService, WorkspaceAssistantHistoryService>();
            services.AddSingleton<IOptions<AssistantHistoryOptions>>(Options.Create(new AssistantHistoryOptions { Enabled = true }));
            services.AddSingleton(provider);
            services.AddSingleton<IOptions<AssistantOptions>>(Options.Create(new AssistantOptions
            {
                Enabled = true,
                AllowWorkspaceKeys = true,
                Model = "basic",
                EncryptionKey = new string('x', 64)
            }));
        }));
        using var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", (await factory.SignInAsync(owner.UserId, TimeSpan.Zero)).Token);
        using var outsider = host.CreateClient();
        outsider.DefaultRequestHeaders.Authorization = new("Bearer", peer.Token);
        var path = $"/api/v1/t/{space.TenantId}/assistant";
        var keys = $"{path}/workspace-keys";
        var save = new { expectedMembershipId = member, provider = "Default", expectedRevision = Guid.Empty, apiKey = "sample", revoke = false };
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync(keys, save)).StatusCode);
        var status = await client.GetFromJsonAsync<AssistantStatusResponse>($"{path}/status");
        Assert.True(status!.IsAvailable);
        Assert.Empty(status.Models!);
        Assert.Empty(status.PersonalModels!);
        var revision = status.WorkspaceKeyRevisions!["Default"];
        var test = new { expectedMembershipId = member, provider = "Default", expectedRevision = revision, model = "basic", confirmBillable = true };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"{keys}/test", test with { confirmBillable = false })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await outsider.PostAsJsonAsync($"{keys}/test", test with { expectedMembershipId = other })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"{keys}/test", test with { expectedRevision = Guid.NewGuid() })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"{keys}/test", test with { expectedMembershipId = other })).StatusCode);
        Assert.Empty(provider.ReceivedCalls());
        using var tested = await client.PostAsJsonAsync($"{keys}/test", test);
        Assert.Equal(HttpStatusCode.NoContent, tested.StatusCode);
        Assert.Empty(await tested.Content.ReadAsStringAsync());
        Assert.Single(provider.ReceivedCalls());

        var history = $"{path}/history/{member}";
        using var created = await client.PostAsync(history, null);
        var chat = (await created.Content.ReadFromJsonAsync<AssistantConversationResponse>())!;
        var ask = new
        {
            question = "Private question",
            locale = "en",
            provider = "Default",
            model = "basic",
            expectedMembershipId = member,
            conversationId = chat.Id,
            fundingSource = "Workspace",
            credentialRevision = revision,
            previousCredentialRevision = (Guid?)null
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync($"{path}/help", ask with { credentialRevision = Guid.Empty })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"{path}/help", ask)).StatusCode);
        var detail = $"{history}/{chat.Id}";
        using var saved = JsonDocument.Parse(await client.GetStringAsync(detail));
        Assert.Equal("Workspace", saved.RootElement.GetProperty("fundingSource").GetString());
        Assert.Equal(revision, saved.RootElement.GetProperty("credentialRevision").GetGuid());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"{path}/help", ask with { fundingSource = "Platform" })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"{path}/help", new
        {
            ask.question,
            ask.locale,
            ask.provider,
            ask.model,
            ask.expectedMembershipId,
            ask.conversationId
        })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync(keys, save with { expectedRevision = revision, apiKey = "replacement" })).StatusCode);
        var next = (await client.GetFromJsonAsync<AssistantStatusResponse>($"{path}/status"))!.WorkspaceKeyRevisions!["Default"];
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync($"{path}/help", ask)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"{path}/help", ask with { credentialRevision = next })).StatusCode);
        Assert.Contains("Private answer", await client.GetStringAsync(detail), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NotFound, (await outsider.GetAsync($"{path}/history/{other}/{chat.Id}")).StatusCode);
        var consent = ask with { credentialRevision = next, previousCredentialRevision = revision };
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"{path}/help", consent with { fundingSource = "Platform" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync($"{path}/help", consent)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync($"{path}/help", consent)).StatusCode);
        using var updated = JsonDocument.Parse(await client.GetStringAsync(detail));
        Assert.Equal(next, updated.RootElement.GetProperty("credentialRevision").GetGuid());
        Assert.Equal(3, provider.ReceivedCalls().Count());
        await using var verify = factory.CreateAdminContext();
        Assert.Equal(3, (await verify.Set<AssistantFundingUsage>().SingleAsync()).Requests);
        Assert.Equal(2, await verify.Set<WorkspaceExchange>().CountAsync());
    }
}
