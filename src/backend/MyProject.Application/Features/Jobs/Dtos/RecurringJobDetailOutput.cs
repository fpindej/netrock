namespace MyProject.Application.Features.Jobs.Dtos;

/// <summary>
/// Detailed output for a single recurring job, including recent execution history.
/// </summary>
/// <param name="Id">The unique job identifier.</param>
/// <param name="Cron">The cron expression for the job schedule.</param>
/// <param name="NextExecution">The next scheduled execution time, or null if paused.</param>
/// <param name="LastExecution">The last execution time, or null if never executed.</param>
/// <param name="LastStatus">
/// The scheduler's current state name for the latest run (e.g. "Succeeded", "Scheduled"), or null if there is none.
/// Not its outcome: a failed attempt reads "Scheduled" while its retry is pending. Use <paramref name="LastRunOutcome"/>.
/// </param>
/// <param name="LastRunOutcome">How the latest run went, whether or not the job is paused.</param>
/// <param name="NextRetryAt">When the pending retry is due, or null if none is scheduled or its time was not read.</param>
/// <param name="IsPaused">Whether the job is currently paused.</param>
/// <param name="CreatedAt">When the job was registered.</param>
/// <param name="ExecutionHistory">Recent execution history entries.</param>
public record RecurringJobDetailOutput(
    string Id,
    string Cron,
    DateTimeOffset? NextExecution,
    DateTimeOffset? LastExecution,
    string? LastStatus,
    JobRunOutcome LastRunOutcome,
    DateTimeOffset? NextRetryAt,
    bool IsPaused,
    DateTimeOffset? CreatedAt,
    IReadOnlyList<JobExecutionOutput> ExecutionHistory
);
