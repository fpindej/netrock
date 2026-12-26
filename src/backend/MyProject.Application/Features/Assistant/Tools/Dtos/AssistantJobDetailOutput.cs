namespace MyProject.Application.Features.Assistant.Tools.Dtos;

/// <summary>
/// A job and its recent runs, bounded to <see cref="MaxRuns"/>.
/// </summary>
/// <param name="Job">The job.</param>
/// <param name="RecentRuns">The most recent runs, newest first.</param>
public sealed record AssistantJobDetailOutput(AssistantJobOutput Job, IReadOnlyList<AssistantJobRunOutput> RecentRuns)
{
    /// <summary>The most runs one tool call returns.</summary>
    public const int MaxRuns = 10;
}
