using System.Data;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Infrastructure.Features.Jobs.RecurringJobs;

/// <summary>
/// Enforces retention even after saving has been disabled or a member suspended. Cascades to the encrypted turns.
/// Workspace history is purged under its row policy without reading any workspace's rows.
/// </summary>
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

        var retentionDays = options.Value.RetentionDays;
        var cutoff = clock.GetUtcNow().UtcDateTime.AddDays(-retentionDays);
        // Legacy history commits on its own first: drift in the workspace history policies says nothing about this
        // table, so its retention still holds when the workspace purge below refuses and the run fails.
        await db.Set<AssistantConversation>().Where(x => x.UpdatedAt <= cutoff).ExecuteDeleteAsync();

        // The workspace policy measures dormancy against the database clock. Binding verifies the deployed policies
        // under the table lock on every run, and a refusal deletes nothing. Deleting is idempotent, so a retry may
        // simply run again. READ COMMITTED rechecks a row renewed by a concurrent turn and keeps it.
        await db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted);
            await DirectoryTransaction.BindHistoryPurgeAsync(db, retentionDays, CancellationToken.None);
            // Literal on purpose: a clause reading a column would need SELECT, which the purge never has.
            await db.Database.ExecuteSqlRawAsync("""DELETE FROM auth."WorkspaceConversations" """);
            await transaction.CommitAsync(CancellationToken.None);
        });
    }
}
