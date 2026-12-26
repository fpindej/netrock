using System.Net;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Options;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Assistant.Services;
using MyProject.Shared;

namespace MyProject.Api.Tests.Features;

/// <summary>
/// Resolves the provider from the real host, so the HTTP client carries every handler the app adds
/// (including the service defaults), with only the network replaced by a counting stub.
/// </summary>
public class AssistantProviderPipelineTests(CustomWebApplicationFactory factory) : IClassFixture<CustomWebApplicationFactory>
{
    [Theory]
    [InlineData(nameof(AnthropicMessagesProvider))]
    [InlineData(nameof(OpenAiChatProvider))]
    public void Provider_UsesIsolatedTransportAndRedactsHeaders(string name)
    {
        var handlers = factory.Services.GetRequiredService<IHttpMessageHandlerFactory>();
        var handler = handlers.CreateHandler(name);
        while (handler is DelegatingHandler wrapper)
        {
            handler = wrapper.InnerHandler!;
        }

        var transport = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.False(transport.AllowAutoRedirect);
        Assert.False(transport.UseCookies);
        var options = factory.Services.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get(name);
        Assert.True(options.ShouldRedactHeaderValue("Authorization"));
        Assert.True(options.ShouldRedactHeaderValue("x-api-key"));
    }

    [Theory]
    [InlineData("Anthropic", 1, 0)]
    [InlineData("OpenAI", 0, 1)]
    [InlineData("Unsupported", 0, 0)]
    public async Task Provider_ServerError_NeverRetriesOrFallsBack(string protocol, int expectedAnthropic, int expectedOpenAi)
    {
        var anthropic = new CountingHandler(HttpStatusCode.InternalServerError);
        var openAi = new CountingHandler(HttpStatusCode.InternalServerError);
        using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("Assistant:Enabled", "true");
            builder.UseSetting("Assistant:EncryptionKey", "test-material-only-for-the-pipeline-fixture");
            builder.UseSetting("Assistant:ApiKey", "test-key");
            builder.UseSetting("Assistant:Model", "test-model");
            builder.UseSetting("Assistant:BaseUrl", "https://provider.test");
            builder.ConfigureTestServices(services =>
            {
                services.AddHttpClient<AnthropicMessagesProvider>()
                    .ConfigurePrimaryHttpMessageHandler(() => anthropic);
                services.AddHttpClient<OpenAiChatProvider>()
                    .ConfigurePrimaryHttpMessageHandler(() => openAi);
            });
        });
        using var scope = host.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<AssistantConnection>().Settings = new AssistantOptions
        {
            Enabled = true,
            Protocol = protocol,
            BaseUrl = "https://provider.test",
            ApiKey = "test-key",
            Model = "test-model"
        };
        var provider = scope.ServiceProvider.GetRequiredService<IAssistantProvider>();

        var result = await provider.CompleteAsync(new AssistantPrompt("s", "u"), CancellationToken.None);

        Assert.Equal(protocol == "Unsupported" ? ErrorMessages.Assistant.NotAvailable : ErrorMessages.Assistant.ProviderFailed, result.Error);
        Assert.Equal(expectedAnthropic, anthropic.Calls);
        Assert.Equal(expectedOpenAi, openAi.Calls);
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
