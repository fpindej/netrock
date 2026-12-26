using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Assistant.Dtos.Tools;

/// <summary>
/// One recent run of a job, without its background job id or exception text.
/// </summary>
public class AssistantJobRunResponse
{
    /// <summary>"Succeeded" or "Failed".</summary>
    public string Status { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>When the run reached that state, or null.</summary>
    public DateTimeOffset? StartedAt { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>How long the run took in milliseconds, or null.</summary>
    public long? DurationMs { [UsedImplicitly] get; [UsedImplicitly] init; }
}
