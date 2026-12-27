using Microsoft.Extensions.DependencyInjection;
using MyProject.Application.Features.Assistant;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Assistant.Services;
using MyProject.Infrastructure.Features.Jobs;
using MyProject.Infrastructure.Features.Jobs.RecurringJobs;

namespace MyProject.Infrastructure.Features.Assistant.Extensions;

internal static class AssistantHistoryExtensions
{
    internal static void AddAssistantHistory(this IServiceCollection services)
    {
        services.AddOptions<AssistantHistoryOptions>()
            .BindConfiguration("Assistant:History")
            .ValidateDataAnnotations()
            .ValidateOnStart();
        services.AddScoped<WorkspaceAssistantHistoryService>();
        services.AddScoped<IAssistantHistoryService, AssistantHistoryService>();
        services.AddScoped<IRecurringJobDefinition, AssistantHistoryCleanupJob>();
    }
}
