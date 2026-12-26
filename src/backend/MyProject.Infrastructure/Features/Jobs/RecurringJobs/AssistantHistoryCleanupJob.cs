using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Infrastructure.Features.Jobs.RecurringJobs;

/// <summary>Enforces retention even after saving has been disabled. Cascades to the encrypted turns.</summary>
internal sealed class AssistantHistoryCleanupJob(
    MyProjectDbContext db, ITenantContext tenant, IOptions<AssistantHistoryOptions> options,
    TimeProvider clock) : IRecurringJobDefinition
{
    public string JobId => "assistant-history-cleanup";
    public string CronExpression => Cron.Hourly();

    public async Task ExecuteAsync()
    {
        if (tenant.Current.Kind != TenantScopeKind.System)
        {
            throw new InvalidOperationException("History cleanup requires the job dispatcher's system scope.");
        }

        var cutoff = clock.GetUtcNow().UtcDateTime.AddDays(-options.Value.RetentionDays);
        await db.Set<AssistantConversation>().Where(x => x.UpdatedAt <= cutoff).ExecuteDeleteAsync();
    }
}
