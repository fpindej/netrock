using JetBrains.Annotations;
using MyProject.Application.Features.Assistant.Tools.Dtos;

namespace MyProject.WebApi.Features.Assistant.Dtos.Tools;

/// <summary>
/// The user's confirmation: the approval token and the exact operation and job they were shown.
/// </summary>
public class ConfirmJobActionRequest
{
    /// <summary>The single-use approval token from the proposal.</summary>
    public string ApprovalToken { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>The proposed operation, unchanged.</summary>
    public AssistantJobOperation Operation { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>The proposed job, unchanged.</summary>
    public string JobId { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;
}
