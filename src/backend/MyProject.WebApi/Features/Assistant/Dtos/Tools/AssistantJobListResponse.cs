using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Assistant.Dtos.Tools;

/// <summary>
/// The bounded result of the job list tool.
/// </summary>
public class AssistantJobListResponse
{
    /// <summary>The jobs, ordered by identifier, at most 100.</summary>
    public IReadOnlyList<AssistantJobResponse> Jobs { [UsedImplicitly] get; [UsedImplicitly] init; } = [];

    /// <summary>Whether more jobs exist than were returned.</summary>
    public bool Truncated { [UsedImplicitly] get; [UsedImplicitly] init; }
}
