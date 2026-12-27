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
        var boundsResponse = false;
        while (handler is DelegatingHandler wrapper)
        {
            boundsResponse |= wrapper is ProviderResponseLimitHandler;
            handler = wrapper.InnerHandler!;
        }

        Assert.True(boundsResponse);
        var transport = Assert.IsType<SocketsHttpHandler>(handler);
        Assert.False(transport.AllowAutoRedirect);
        Assert.False(transport.UseCookies);
        var options = factory.Services.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>().Get(name);
        Assert.True(options.ShouldRedactHeaderValue("Authorization"));
        Assert.True(options.ShouldRedactHeaderValue("x-api-key"));
    }

    [Theory]
    [InlineData("Anthropic", HttpStatusCode.InternalServerError, 1, 0)]
    [InlineData("Anthropic", HttpStatusCode.TemporaryRedirect, 1, 0)]
    [InlineData("OpenAI", HttpStatusCode.InternalServerError, 0, 1)]
    [InlineData("OpenAI", HttpStatusCode.TemporaryRedirect, 0, 1)]
    [InlineData("Unsupported", HttpStatusCode.InternalServerError, 0, 0)]
    public async Task Provider_Failure_NeverRetriesRedirectsOrFallsBack(
        string protocol, HttpStatusCode status, int expectedAnthropic, int expectedOpenAi)
    {
        var anthropic = new CountingHandler(status);
        var openAi = new CountingHandler(status);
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
        var connection = scope.ServiceProvider.GetRequiredService<AssistantConnection>();
        connection.Settings = new AssistantOptions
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
        // The routed adapter consumes the scoped reservation the settings service rechecks, so rechecks never need it.
        Assert.Equal(protocol == "Unsupported", connection.Settings is not null);
        Assert.Equal(expectedAnthropic, anthropic.Calls);
        Assert.Equal(expectedOpenAi, openAi.Calls);
        if (expectedAnthropic > 0)
        {
            Assert.True(anthropic.HasExpectedCredential);
            Assert.True(anthropic.HasAnthropicVersion);
        }
        if (expectedOpenAi > 0)
        {
            Assert.True(openAi.HasExpectedCredential);
            Assert.False(openAi.HasAnthropicVersion);
        }
    }

    private sealed class CountingHandler(HttpStatusCode status) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => _calls;
        public bool HasExpectedCredential { get; private set; }
        public bool HasAnthropicVersion { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HasExpectedCredential = request.Headers.Authorization is { Scheme: "Bearer", Parameter: "test-key" }
                && !request.Headers.Contains("x-api-key");
            HasAnthropicVersion = request.Headers.Contains("anthropic-version");
            Interlocked.Increment(ref _calls);
            var response = new HttpResponseMessage(status);
            if (status == HttpStatusCode.TemporaryRedirect)
            {
                response.Headers.Location = new Uri("https://unapproved.test/redirect");
            }

            return Task.FromResult(response);
        }
    }
}
