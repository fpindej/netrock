using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using MyProject.Application.Cryptography;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Application.Features.Assistant;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Assistant.Services;

namespace MyProject.Infrastructure.Features.Assistant.Extensions;

/// <summary>
/// Extension methods for registering the read-only help assistant.
/// </summary>
public static class ServiceCollectionExtensions
{
    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the assistant options, the runtime switch, the assistant service and the Anthropic
        /// Messages provider. The provider's HTTP client has no resilience handler: a billed request is
        /// never retried, and the configured timeout is the only one that applies.
        /// </summary>
        /// <returns>The service collection for chaining.</returns>
        public IServiceCollection AddAssistantServices()
        {
            services.AddOptions<AssistantOptions>()
                .BindConfiguration(AssistantOptions.SectionName)
                .ValidateDataAnnotations()
                .ValidateOnStart();

            // The service defaults add a standard resilience handler to every client, which retries and applies
            // its own 10 s attempt timeout. Both are wrong for a slow, billed, non-idempotent completion, so this
            // client drops it (an evaluation API: revisit when it is stabilized or replaced).
#pragma warning disable EXTEXP0001
            services.AddHttpClient<IAssistantProvider, AnthropicMessagesProvider>(client =>
                    client.Timeout = Timeout.InfiniteTimeSpan)
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
                .RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001

            services.AddMemoryCache();
            services.AddKeyedSingleton<ISecretEncryptionService>(AssistantOptions.SectionName, (sp, _) =>
                new AesGcmEncryptionService(sp.GetRequiredService<IOptions<ExternalAuthOptions>>(), "assistant-provider-encryption"u8));
            services.AddScoped<AssistantConnection>();
            services.AddScoped<IAssistantSettingsService, AssistantSettingsService>();
            services.AddScoped<IAssistantService, AssistantService>();
            return services;
        }
    }
}
