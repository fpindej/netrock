using System.Collections.Concurrent;
using System.Text.Json;
using Hangfire;
using Hangfire.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Jobs;
using MyProject.Application.Features.Jobs.Dtos;
using MyProject.Infrastructure.Features.Jobs.Extensions;
using MyProject.Infrastructure.Features.Jobs.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Jobs.Services;

/// <summary>
/// Provides Hangfire recurring job management operations for the admin API.
/// Uses the DI-based <see cref="IRecurringJobManager"/> and <see cref="JobStorage"/>
/// to query, trigger, pause, and remove recurring jobs.
/// <para>
/// Pause state is persisted to the database, the source of truth shared by every instance, and cached in a static
/// dictionary that the job list reads. A mutation reads the persisted state and refreshes the cache from it.
/// </para>
/// <para>
/// Pause, resume, removal and the re-registration of each job by a restore hold the per-job
/// <see cref="IJobMutationLock"/> across every instance, and read the scheduler and the pause state only after
/// taking it, so overlapping mutations of one job run one after another: a mutation that waits sees the outcome of
/// the one before it (a removed job is not found, a paused job is already paused).
/// </para>
/// <para>
/// Each mutation is audited with the caller as the actor as soon as its change takes effect, before any later
/// step that can still throw, so a mutation that fails part-way is still attributed (a retried pause, resume or
/// removal would change nothing and record nothing). Nothing is recorded for a mutation that fails before its
/// first change or for a no-op success (pausing a paused job, resuming a job that is not paused).
/// The audit writes take no cancellation token, so a client disconnect cannot cancel the record of a completed
/// mutation.
/// </para>
/// </summary>
internal sealed class JobManagementService(
    ILogger<JobManagementService> logger,
    MyProjectDbContext dbContext,
    IRecurringJobManager jobManager,
    JobStorage jobStorage,
    IEnumerable<IRecurringJobDefinition> jobDefinitions,
    IAuditService auditService,
    IJobMutationLock jobMutationLock,
    TimeProvider timeProvider) : IJobManagementService
{
    /// <summary>
    /// In-memory cache of paused job cron expressions, backed by the <c>hangfire.pausedjobs</c> table.
    /// Thread-safe since Hangfire may run on multiple workers.
    /// </summary>
    internal static readonly ConcurrentDictionary<string, string> PausedJobCrons = new();

    /// <summary>
    /// Cron expression that effectively pauses a job by scheduling it far in the future.
    /// Hangfire does not have a native pause; setting cron to "0 0 31 2 *" (Feb 31) ensures it never fires.
    /// </summary>
    internal const string NeverCron = "0 0 31 2 *";

    /// <summary>
    /// Logged in place of a requested job id that matches neither a scheduled job nor a job definition.
    /// </summary>
    internal const string UnknownJobLabel = "(unknown)";

    /// <inheritdoc />
    public Task<IReadOnlyList<RecurringJobOutput>> GetRecurringJobsAsync()
    {
        using var connection = jobStorage.GetConnection();
        var recurringJobs = connection.GetRecurringJobs();

        var result = recurringJobs.Select(job => new RecurringJobOutput(
            Id: job.Id,
            Cron: PausedJobCrons.TryGetValue(job.Id, out var pausedCron) ? pausedCron : job.Cron,
            NextExecution: job.NextExecution.HasValue
                ? new DateTimeOffset(job.NextExecution.Value, TimeSpan.Zero)
                : null,
            LastExecution: job.LastExecution.HasValue
                ? new DateTimeOffset(job.LastExecution.Value, TimeSpan.Zero)
                : null,
            LastStatus: job.LastJobState,
            IsPaused: pausedCron is not null,
            CreatedAt: job.CreatedAt.HasValue
                ? new DateTimeOffset(job.CreatedAt.Value, TimeSpan.Zero)
                : null
        )).ToList();

        return Task.FromResult<IReadOnlyList<RecurringJobOutput>>(result);
    }

    /// <inheritdoc />
    public Task<Result<RecurringJobDetailOutput>> GetRecurringJobDetailAsync(string jobId)
    {
        using var connection = jobStorage.GetConnection();
        var recurringJobs = connection.GetRecurringJobs();
        var job = recurringJobs.FirstOrDefault(j => j.Id == jobId);

        if (job is null)
        {
            return Task.FromResult(Result<RecurringJobDetailOutput>.Failure(ErrorMessages.Jobs.NotFound, ErrorType.NotFound));
        }

        var displayCron = PausedJobCrons.TryGetValue(job.Id, out var pausedCron) ? pausedCron : job.Cron;

        var executionHistory = GetRecentExecutions(job);

        var detail = new RecurringJobDetailOutput(
            Id: job.Id,
            Cron: displayCron,
            NextExecution: job.NextExecution.HasValue
                ? new DateTimeOffset(job.NextExecution.Value, TimeSpan.Zero)
                : null,
            LastExecution: job.LastExecution.HasValue
                ? new DateTimeOffset(job.LastExecution.Value, TimeSpan.Zero)
                : null,
            LastStatus: job.LastJobState,
            IsPaused: pausedCron is not null,
            CreatedAt: job.CreatedAt.HasValue
                ? new DateTimeOffset(job.CreatedAt.Value, TimeSpan.Zero)
                : null,
            ExecutionHistory: executionHistory
        );

        return Task.FromResult(Result<RecurringJobDetailOutput>.Success(detail));
    }

    /// <inheritdoc />
    public async Task<Result> TriggerJobAsync(Guid callerUserId, string jobId)
    {
        var job = FindJob(jobId);
        if (job is null)
        {
            logger.LogWarning("Attempted to trigger non-existent job '{JobId}'", DescribeMissingJob(jobId));
            return Result.Failure(ErrorMessages.Jobs.NotFound, ErrorType.NotFound);
        }

        try
        {
            jobManager.Trigger(jobId);
            logger.LogInformation("Manually triggered job '{JobId}'", job.Id);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to trigger job '{JobId}'", job.Id);
            return Result.Failure(ErrorMessages.Jobs.TriggerFailed);
        }

        await LogJobAuditAsync(AuditActions.AdminTriggerJob, callerUserId, jobId);
        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result> RemoveJobAsync(Guid callerUserId, string jobId)
    {
        await using var mutationLock = await jobMutationLock.AcquireAsync(jobId);

        // Checked under the lock, so a removal that waited for an overlapping one finds the job gone
        var job = FindJob(jobId);
        if (job is null)
        {
            logger.LogWarning("Attempted to remove non-existent job '{JobId}'", DescribeMissingJob(jobId));
            return Result.Failure(ErrorMessages.Jobs.NotFound, ErrorType.NotFound);
        }

        jobManager.RemoveIfExists(jobId);

        // Audit first (LogAsync never throws): the job is gone from the scheduler, so the removal is attributed
        // even if the pause-state cleanup below throws
        await LogJobAuditAsync(AuditActions.AdminRemoveJob, callerUserId, jobId);

        var pausedJob = await dbContext.PausedJobs.FirstOrDefaultAsync(p => p.JobId == jobId);
        if (pausedJob is not null)
        {
            dbContext.PausedJobs.Remove(pausedJob);
            await dbContext.SaveChangesAsync();
        }

        PausedJobCrons.TryRemove(jobId, out _);
        logger.LogWarning("Removed recurring job '{JobId}'", job.Id);
        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result> PauseJobAsync(Guid callerUserId, string jobId)
    {
        await using var mutationLock = await jobMutationLock.AcquireAsync(jobId);

        var job = FindJob(jobId);
        if (job is null)
        {
            logger.LogWarning("Attempted to pause non-existent job '{JobId}'", DescribeMissingJob(jobId));
            return Result.Failure(ErrorMessages.Jobs.NotFound, ErrorType.NotFound);
        }

        if (await LoadPauseStateAsync(jobId) is not null)
        {
            logger.LogDebug("Job '{JobId}' is already paused", job.Id);
            return Result.Success();
        }

        dbContext.PausedJobs.Add(new PausedJob
        {
            Id = Guid.NewGuid(),
            JobId = jobId,
            OriginalCron = job.Cron,
            PausedAt = timeProvider.GetUtcNow().UtcDateTime
        });
        await dbContext.SaveChangesAsync();

        PausedJobCrons[jobId] = job.Cron;

        // Audit first (LogAsync never throws): the pause is persisted and applied at the next startup, so it is
        // attributed even if the scheduler update below throws
        await LogJobAuditAsync(AuditActions.AdminPauseJob, callerUserId, jobId);

        jobManager.AddOrUpdate(jobId, () => ApplicationBuilderExtensions.ExecuteJobAsync(jobId), NeverCron);
        logger.LogInformation("Paused job '{JobId}' (original cron: '{OriginalCron}')", job.Id, job.Cron);
        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result> ResumeJobAsync(Guid callerUserId, string jobId)
    {
        await using var mutationLock = await jobMutationLock.AcquireAsync(jobId);

        // Checked under the lock, so a resume that waited for an overlapping removal finds the job gone and cannot
        // put it back on the scheduler
        var job = FindJob(jobId);
        if (job is null)
        {
            logger.LogWarning("Attempted to resume non-existent job '{JobId}'", DescribeMissingJob(jobId));
            return Result.Failure(ErrorMessages.Jobs.NotFound, ErrorType.NotFound);
        }

        var pausedJob = await LoadPauseStateAsync(jobId);
        if (pausedJob is null)
        {
            logger.LogDebug("Job '{JobId}' is not paused, nothing to resume", job.Id);
            return Result.Success();
        }

        var originalCron = pausedJob.OriginalCron;
        dbContext.PausedJobs.Remove(pausedJob);
        await dbContext.SaveChangesAsync();
        PausedJobCrons.TryRemove(jobId, out _);

        // Audit first (LogAsync never throws): the pause state is cleared, so the job is back on its schedule from the
        // next startup at the latest, and the resume is attributed even if the scheduler update below throws
        await LogJobAuditAsync(AuditActions.AdminResumeJob, callerUserId, jobId);

        jobManager.AddOrUpdate(jobId, () => ApplicationBuilderExtensions.ExecuteJobAsync(jobId), originalCron);
        logger.LogInformation("Resumed job '{JobId}' (restored cron: '{RestoredCron}')", job.Id, originalCron);
        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result> RestoreJobsAsync(Guid callerUserId)
    {
        var definitions = jobDefinitions.ToList();
        var restoredCount = 0;

        try
        {
            foreach (var definition in definitions)
            {
                // One job lock at a time, never two held, so a restore cannot deadlock with another restore
                await using var mutationLock = await jobMutationLock.AcquireAsync(definition.JobId);

                var isPaused = await LoadPauseStateAsync(definition.JobId) is not null;
                var cron = isPaused ? NeverCron : definition.CronExpression;

                jobManager.AddOrUpdate(
                    definition.JobId,
                    () => ApplicationBuilderExtensions.ExecuteJobAsync(definition.JobId),
                    cron);
                restoredCount++;

                logger.LogInformation(
                    "Restored job '{JobId}' with cron '{Cron}'{PauseNote}",
                    definition.JobId,
                    definition.CronExpression,
                    isPaused ? " (paused)" : "");
            }

            logger.LogInformation("Restored {Count} recurring job(s)", definitions.Count);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to restore jobs after re-registering {RestoredCount} of {Count} definition(s)",
                restoredCount, definitions.Count);

            // The definitions re-registered before the failure stay registered, so a partial restore is attributed
            if (restoredCount > 0)
            {
                await LogRestoreAuditAsync(callerUserId, restoredCount, success: false);
            }

            return Result.Failure(ErrorMessages.Jobs.RestoreFailed);
        }

        await LogRestoreAuditAsync(callerUserId, restoredCount, success: true);
        return Result.Success();
    }

    /// <summary>
    /// Records the platform audit event of a mutation of a single job, with the caller as the actor.
    /// </summary>
    private Task LogJobAuditAsync(string action, Guid callerUserId, string jobId) =>
        auditService.LogAsync(action, userId: callerUserId,
            metadata: JsonSerializer.Serialize(new { jobId, authorityScope = AuditAuthorityScopes.Platform }));

    /// <summary>
    /// Records the platform audit event of a restore, with the caller as the actor. The operation reports only how
    /// many definitions it re-registered (including jobs that were not missing) and whether it re-registered all
    /// of them, so that is what is recorded.
    /// </summary>
    private Task LogRestoreAuditAsync(Guid callerUserId, int definitionCount, bool success) =>
        auditService.LogAsync(AuditActions.AdminRestoreJobs, userId: callerUserId,
            metadata: JsonSerializer.Serialize(new
            {
                definitionCount,
                success,
                authorityScope = AuditAuthorityScopes.Platform
            }));

    /// <summary>
    /// Reads the persisted pause state of a job and refreshes this process's cache from it, so a pause, resume or
    /// removal made on another instance is seen here. Call it only while holding the job's mutation lock.
    /// </summary>
    /// <returns>The pause row, or <c>null</c> when the job is not paused.</returns>
    private async Task<PausedJob?> LoadPauseStateAsync(string jobId)
    {
        var pausedJob = await dbContext.PausedJobs.FirstOrDefaultAsync(p => p.JobId == jobId);
        if (pausedJob is null)
        {
            PausedJobCrons.TryRemove(jobId, out _);
        }
        else
        {
            PausedJobCrons[jobId] = pausedJob.OriginalCron;
        }

        return pausedJob;
    }

    /// <summary>
    /// Finds a recurring job in the scheduler. The requested id is caller input, so log the
    /// <see cref="RecurringJobDto.Id"/> of the returned job instead of it.
    /// </summary>
    /// <returns>The stored job, or <c>null</c> when none has the id.</returns>
    private RecurringJobDto? FindJob(string jobId)
    {
        using var connection = jobStorage.GetConnection();
        return connection.GetRecurringJobs().FirstOrDefault(j => j.Id == jobId);
    }

    /// <summary>
    /// Names a job that is not on the scheduler for the logs without writing the requested id, which is caller
    /// input: the id from the matching job definition (a removed job that a restore brings back), or
    /// <see cref="UnknownJobLabel"/>.
    /// </summary>
    private string DescribeMissingJob(string jobId) =>
        jobDefinitions.FirstOrDefault(d => d.JobId == jobId)?.JobId ?? UnknownJobLabel;

    private IReadOnlyList<JobExecutionOutput> GetRecentExecutions(RecurringJobDto job)
    {
        if (string.IsNullOrEmpty(job.LastJobId))
        {
            return [];
        }

        var monitoringApi = jobStorage.GetMonitoringApi();
        var history = new List<JobExecutionOutput>();

        var succeededJobs = monitoringApi.SucceededJobs(0, 20);
        foreach (var succeeded in succeededJobs.Where(s => s.Value.Job?.Type == job.Job?.Type))
        {
            history.Add(new JobExecutionOutput(
                JobId: succeeded.Key,
                Status: "Succeeded",
                StartedAt: succeeded.Value.SucceededAt.HasValue
                    ? new DateTimeOffset(succeeded.Value.SucceededAt.Value, TimeSpan.Zero)
                    : null,
                Duration: succeeded.Value.TotalDuration.HasValue
                    ? TimeSpan.FromMilliseconds(succeeded.Value.TotalDuration.Value)
                    : null,
                Error: null
            ));
        }

        var failedJobs = monitoringApi.FailedJobs(0, 20);
        foreach (var failed in failedJobs.Where(f => f.Value.Job?.Type == job.Job?.Type))
        {
            history.Add(new JobExecutionOutput(
                JobId: failed.Key,
                Status: "Failed",
                StartedAt: failed.Value.FailedAt.HasValue
                    ? new DateTimeOffset(failed.Value.FailedAt.Value, TimeSpan.Zero)
                    : null,
                Duration: null,
                Error: failed.Value.ExceptionMessage
            ));
        }

        return history
            .OrderByDescending(e => e.StartedAt)
            .Take(10)
            .ToList();
    }
}
