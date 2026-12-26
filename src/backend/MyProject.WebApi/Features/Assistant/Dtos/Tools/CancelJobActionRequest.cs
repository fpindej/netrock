using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Assistant.Dtos.Tools;

/// <summary>
/// Withdraws an outstanding proposal.
/// </summary>
public class CancelJobActionRequest
{
    /// <summary>The approval token from the proposal.</summary>
    public string ApprovalToken { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;
}
