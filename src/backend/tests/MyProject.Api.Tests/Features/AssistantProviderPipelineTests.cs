using System.Net;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Infrastructure.Features.Assistant.Services;
using MyProject.Shared;

namespace MyProject.Api.Tests.Features;

/// <summary>
/// Resolves the provider from the real host, so the HTTP client carries every handler the app adds
/// (including the service defaults), with only the network replaced by a counting stub.
/// </summary>
public class AssistantProviderPipelineTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    [Fact]
    public async Task Provider_ServerError_IsSentExactlyOnce()
    {
        var stub = new CountingHandler(HttpStatusCode.InternalServerError);
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Assistant:Enabled", "true");
            builder.UseSetting("Assistant:ApiKey", "test-key");
            builder.UseSetting("Assistant:Model", "test-model");
            builder.UseSetting("Assistant:BaseUrl", "https://provider.test");
            builder.ConfigureTestServices(services =>
                services.AddHttpClient<IAssistantProvider, AnthropicMessagesProvider>()
                    .ConfigurePrimaryHttpMessageHandler(() => stub));
        });
        using var scope = host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<AssistantConnection>().Settings =
            new Infrastructure.Features.Assistant.Options.AssistantOptions { Enabled = true, BaseUrl = "https://provider.test", ApiKey = "test-key", Model = "test-model" };
        var provider = scope.ServiceProvider.GetRequiredService<IAssistantProvider>();

        var result = await provider.CompleteAsync(new AssistantPrompt("s", "u"), CancellationToken.None);

        Assert.Equal(ErrorMessages.Assistant.ProviderFailed, result.Error);
        Assert.Equal(1, stub.Calls);
    }

    private sealed class CountingHandler(HttpStatusCode status) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => _calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(new HttpResponseMessage(status));
        }
    }
}
