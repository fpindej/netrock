using JetBrains.Annotations;
using MyProject.Application.Features.Assistant.Tools.Dtos;

namespace MyProject.WebApi.Features.Assistant.Dtos.Tools;

/// <summary>
/// The outcome of a confirmed action.
/// </summary>
public class AssistantActionResultResponse
{
    /// <summary>The change that was made: Pause or Resume.</summary>
    public AssistantJobOperation Operation { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>The affected job.</summary>
    public string JobId { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>Whether the job is paused now.</summary>
    public bool IsPaused { [UsedImplicitly] get; [UsedImplicitly] init; }
}
