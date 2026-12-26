using JetBrains.Annotations;
using MyProject.Application.Features.Jobs.Dtos;

namespace MyProject.WebApi.Features.Assistant.Dtos.Tools;

/// <summary>
/// A recurring job as an assistant tool returns it: schedule and state only, never arguments, background job ids
/// or error text. Render every value as text.
/// </summary>
public class AssistantJobResponse
{
    /// <summary>The recurring job identifier.</summary>
    public string Id { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>The cron schedule (the original schedule while paused).</summary>
    public string Cron { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>Whether the job is paused.</summary>
    public bool IsPaused { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>The next scheduled run, or null.</summary>
    public DateTimeOffset? NextExecution { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>The last run, or null if it never ran.</summary>
    public DateTimeOffset? LastExecution { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// How the latest run went: NeverRun, Running, Succeeded, Retrying, Failed or Unknown. Treat a value you do not
    /// know as Unknown.
    /// </summary>
    public JobRunOutcome LastRunOutcome { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>When a pending retry is due, or null.</summary>
    public DateTimeOffset? NextRetryAt { [UsedImplicitly] get; [UsedImplicitly] init; }
}
