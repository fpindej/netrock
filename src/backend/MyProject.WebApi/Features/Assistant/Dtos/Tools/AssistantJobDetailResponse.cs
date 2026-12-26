using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Assistant.Dtos.Tools;

/// <summary>
/// The result of the job detail tool.
/// </summary>
public class AssistantJobDetailResponse
{
    /// <summary>The job.</summary>
    public AssistantJobResponse Job { [UsedImplicitly] get; [UsedImplicitly] init; } = new();

    /// <summary>The most recent runs, newest first, at most 10.</summary>
    public IReadOnlyList<AssistantJobRunResponse> RecentRuns { [UsedImplicitly] get; [UsedImplicitly] init; } = [];
}
