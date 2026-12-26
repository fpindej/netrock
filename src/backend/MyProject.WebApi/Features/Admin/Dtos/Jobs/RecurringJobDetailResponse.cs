using JetBrains.Annotations;
using MyProject.Application.Features.Jobs.Dtos;

namespace MyProject.WebApi.Features.Admin.Dtos.Jobs;

/// <summary>
/// Detailed recurring job response including execution history.
/// </summary>
public class RecurringJobDetailResponse
{
    /// <summary>
    /// The unique job identifier.
    /// </summary>
    public string Id { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>
    /// The cron expression for the job schedule.
    /// </summary>
    public string Cron { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>
    /// The next scheduled execution time, or null if paused.
    /// </summary>
    public DateTimeOffset? NextExecution { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The last execution time, or null if never executed.
    /// </summary>
    public DateTimeOffset? LastExecution { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The scheduler's current state name for the latest run (e.g. "Succeeded", "Scheduled"), or null if there is none.
    /// It is not the outcome: a failed attempt reads "Scheduled" while its retry is pending, and "Failed" only once no
    /// retry is left. Use lastRunOutcome to tell whether the job is failing.
    /// </summary>
    public string? LastStatus { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// How the latest run went, retries included: NeverRun, Running (executing, or its first attempt is queued),
    /// Succeeded, Retrying (the last attempt failed and a retry is pending), Failed (no retry is left) or Unknown (the
    /// result is no longer stored). Independent of isPaused. Treat a value you do not know as Unknown.
    /// </summary>
    public JobRunOutcome LastRunOutcome { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// When the pending retry is due. Can be null while lastRunOutcome is Retrying, for example when the retry is
    /// already queued. Always null for every other outcome.
    /// </summary>
    public DateTimeOffset? NextRetryAt { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Whether the job is currently paused.
    /// </summary>
    public bool IsPaused { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// When the job was registered.
    /// </summary>
    public DateTimeOffset? CreatedAt { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// Recent execution history entries.
    /// </summary>
    public IReadOnlyList<JobExecutionResponse> ExecutionHistory { [UsedImplicitly] get; [UsedImplicitly] init; } = [];
}
