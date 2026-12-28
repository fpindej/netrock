using Microsoft.Extensions.DependencyInjection;
using MyProject.Application.Features.Assistant;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Assistant.Services;

namespace MyProject.Infrastructure.Features.Assistant.Extensions;

/// <summary>
/// Extension methods for registering the assistant.
/// </summary>
public static class ServiceCollectionExtensions
{
    private static void ConfigureProvider<T>(IServiceCollection services, bool rejectEof = false) where T : class, IAssistantProvider
    {
#pragma warning disable EXTEXP0001
        services.AddHttpClient<T>(client => client.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false })
            .AddHttpMessageHandler(() => new ProviderResponseLimitHandler(rejectEof))
            .RedactLoggedHeaders(_ => true)
            .RemoveAllResilienceHandlers();
#pragma warning restore EXTEXP0001
    }

    extension(IServiceCollection services)
    {
        /// <summary>
        /// Registers the assistant options, the runtime switch, the assistant service and both SDK adapters.
        /// The HTTP clients have no resilience handler: a billed request is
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
            ConfigureProvider<AnthropicMessagesProvider>(services);
            ConfigureProvider<OpenAiChatProvider>(services, rejectEof: true);
            services.AddScoped<IAssistantProvider, AssistantProviderRouter>();
            services.AddAssistantProtection();
            services.AddAssistantHistory();
            services.AddScoped<AssistantPersonalKeyService>();
            services.AddScoped<IAssistantPersonalKeyService>(sp => sp.GetRequiredService<AssistantPersonalKeyService>());
            services.AddMemoryCache();
            services.AddScoped<AssistantConnection>();
            services.AddScoped<AssistantWorkspaceKeyCodec>();
            services.AddScoped<AssistantWorkspacePolicyService>();
            services.AddScoped<IAssistantWorkspaceKeyService>(sp => sp.GetRequiredService<AssistantWorkspacePolicyService>());
            services.AddScoped<IAssistantWorkspacePolicyService>(sp => sp.GetRequiredService<AssistantWorkspacePolicyService>());
            services.AddScoped<WorkspaceAssistantAccess>();
            services.AddScoped<PlatformAssistantAccess>();
            services.AddScoped<IAssistantSettingsService, AssistantSettingsService>();
            services.AddScoped<IAssistantService, AssistantService>();
            return services;
        }
    }
}
