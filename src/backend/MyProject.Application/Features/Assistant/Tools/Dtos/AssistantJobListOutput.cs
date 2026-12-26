namespace MyProject.Application.Features.Assistant.Tools.Dtos;

/// <summary>
/// The bounded job list a tool returns.
/// </summary>
/// <param name="Jobs">The jobs, ordered by identifier, at most <see cref="MaxJobs"/>.</param>
/// <param name="Truncated">Whether more jobs exist than were returned.</param>
public sealed record AssistantJobListOutput(IReadOnlyList<AssistantJobOutput> Jobs, bool Truncated)
{
    /// <summary>The most jobs one tool call returns.</summary>
    public const int MaxJobs = 100;
}
