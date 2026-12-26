using MyProject.Application.Features.Jobs.Dtos;

namespace MyProject.Application.Features.Assistant.Tools.Dtos;

/// <summary>
/// A safe projection of a recurring job: schedule and state only, never arguments, background job ids or errors.
/// </summary>
/// <param name="Id">The recurring job identifier.</param>
/// <param name="Cron">The job's schedule (the original schedule while paused).</param>
/// <param name="IsPaused">Whether the job is paused.</param>
/// <param name="NextExecution">The next scheduled run, or null.</param>
/// <param name="LastExecution">The last run, or null.</param>
/// <param name="LastRunOutcome">How the latest run went.</param>
/// <param name="NextRetryAt">When a pending retry is due, or null.</param>
public sealed record AssistantJobOutput(
    string Id,
    string Cron,
    bool IsPaused,
    DateTimeOffset? NextExecution,
    DateTimeOffset? LastExecution,
    JobRunOutcome LastRunOutcome,
    DateTimeOffset? NextRetryAt);
