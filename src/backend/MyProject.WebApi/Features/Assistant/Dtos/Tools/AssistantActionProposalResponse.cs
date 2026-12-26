using JetBrains.Annotations;
using MyProject.Application.Features.Assistant.Tools.Dtos;

namespace MyProject.WebApi.Features.Assistant.Dtos.Tools;

/// <summary>
/// A proposed action awaiting explicit confirmation. Show the operation, the job and the consequence, and send
/// the token back only when the user confirms.
/// </summary>
public class AssistantActionProposalResponse
{
    /// <summary>The opaque single-use approval token. Keep it in memory only; never store or log it.</summary>
    public string ApprovalToken { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>The proposed change: Pause or Resume.</summary>
    public AssistantJobOperation Operation { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>The affected job.</summary>
    public string JobId { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>Whether the job was paused when the action was proposed.</summary>
    public bool IsPaused { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>When the approval stops being accepted.</summary>
    public DateTimeOffset ExpiresAt { [UsedImplicitly] get; [UsedImplicitly] init; }
}
