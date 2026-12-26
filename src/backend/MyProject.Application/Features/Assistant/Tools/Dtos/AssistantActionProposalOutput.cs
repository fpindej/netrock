namespace MyProject.Application.Features.Assistant.Tools.Dtos;

/// <summary>
/// A proposed action awaiting the user's explicit confirmation.
/// </summary>
/// <param name="ApprovalToken">The opaque single-use token. Only its hash is stored.</param>
/// <param name="Operation">The proposed change.</param>
/// <param name="JobId">The affected job.</param>
/// <param name="IsPaused">The job's state when the action was proposed.</param>
/// <param name="ExpiresAt">When the approval stops being accepted.</param>
public sealed record AssistantActionProposalOutput(
    string ApprovalToken,
    AssistantJobOperation Operation,
    string JobId,
    bool IsPaused,
    DateTimeOffset ExpiresAt);
