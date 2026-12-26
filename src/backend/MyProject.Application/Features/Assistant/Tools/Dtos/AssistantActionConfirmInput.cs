namespace MyProject.Application.Features.Assistant.Tools.Dtos;

/// <summary>
/// A confirmation: the approval token and the exact arguments the user saw. Any difference rejects it.
/// </summary>
/// <param name="ApprovalToken">The single-use token from the proposal.</param>
/// <param name="Operation">The operation that was proposed.</param>
/// <param name="JobId">The job that was proposed.</param>
public sealed record AssistantActionConfirmInput(string ApprovalToken, AssistantJobOperation Operation, string JobId);
