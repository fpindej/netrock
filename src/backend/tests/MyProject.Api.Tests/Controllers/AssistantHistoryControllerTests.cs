using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.WebApi.Features.Assistant.Dtos;

namespace MyProject.Api.Tests.Controllers;

public sealed class AssistantHistoryControllerTests : IClassFixture<CustomWebApplicationFactory>
{
    private const string Url = "/api/v1/assistant/conversations";
    private readonly CustomWebApplicationFactory _factory;

    public AssistantHistoryControllerTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _factory.ResetMocks();
    }

    private static string Auth(Guid owner) =>
        TestAuth.WithUserAndPermissions(owner, AppPermissions.Assistant.Use, AppPermissions.Assistant.History);

    [Theory]
    [InlineData(null, HttpStatusCode.Unauthorized)]
    [InlineData(AppPermissions.Assistant.Use, HttpStatusCode.Forbidden)]
    [InlineData(AppPermissions.Assistant.History, HttpStatusCode.Forbidden)]
    [InlineData(AppPermissions.AssistantSettings.Manage, HttpStatusCode.Forbidden)]
    public async Task History_AllEndpointsRequireBothPermissions(string? permission, HttpStatusCode expected)
    {
        using var client = _factory.CreateClient();
        if (permission is not null)
        {
            client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", TestAuth.WithPermissions(permission));
        }
        var detail = $"{Url}/{Guid.NewGuid()}";

        Assert.Equal(expected, (await client.GetAsync(Url)).StatusCode);
        Assert.Equal(expected, (await client.PostAsync(Url, null)).StatusCode);
        Assert.Equal(expected, (await client.GetAsync(detail)).StatusCode);
        Assert.Equal(expected, (await client.PatchAsJsonAsync(detail, new { title = "title" })).StatusCode);
        Assert.Equal(expected, (await client.DeleteAsync(detail)).StatusCode);
    }

    [Fact]
    public async Task History_OffByDefault_ResolvesWithoutEncryptionMaterial()
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", Auth(Guid.NewGuid()));

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Url)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync(Url, null)).StatusCode);
    }

    [Fact]
    public async Task History_AuthenticatedOwnerOnly_NoStoreAndRootRelativeLocation()
    {
        _factory.AssistantSettingsService.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(new AssistantStatusOutput(true, "one"));
        using var host = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IOptions<AssistantHistoryOptions>>(Options.Create(new AssistantHistoryOptions { Enabled = true }));
            services.AddSingleton<IOptions<AssistantOptions>>(Options.Create(new AssistantOptions
            {
                Enabled = true,
                EncryptionKey = "test-history-key-for-integration-only"
            }));
        }));
        using var owner = host.CreateClient();
        using var other = host.CreateClient();
        owner.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", Auth(Guid.NewGuid()));
        other.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", Auth(Guid.NewGuid()));

        var created = await owner.PostAsync(Url, null);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var item = await created.Content.ReadFromJsonAsync<AssistantConversationResponse>();
        Assert.NotNull(item);
        var detail = $"{Url}/{item.Id}";
        Assert.Equal(detail, created.Headers.Location?.OriginalString);
        Assert.Empty(item.Turns);
        Assert.True(created.Headers.CacheControl?.NoStore);

        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PatchAsJsonAsync(detail, new { title = "  " })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PatchAsJsonAsync(detail, new { title = "line\nbreak" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await owner.PatchAsJsonAsync(detail, new { title = new string('x', 101) })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.PatchAsJsonAsync(detail, new { title = "Private chat" })).StatusCode);

        var list = await owner.GetAsync(Url);
        Assert.True(list.Headers.CacheControl?.NoStore);
        var history = await list.Content.ReadFromJsonAsync<AssistantHistoryResponse>();
        Assert.NotNull(history);
        Assert.Equal("Private chat", Assert.Single(history.Conversations).Title);
        Assert.Equal("Private chat", (await owner.GetFromJsonAsync<AssistantConversationResponse>(detail))?.Title);

        Assert.Empty((await other.GetFromJsonAsync<AssistantHistoryResponse>(Url))!.Conversations);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync(detail)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PatchAsJsonAsync(detail, new { title = "edit" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync(detail)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await owner.DeleteAsync(detail)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await owner.GetAsync(detail)).StatusCode);
    }
}
