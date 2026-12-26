namespace MyProject.Application.Features.Assistant.Tools.Dtos;

/// <summary>
/// The outcome of a confirmed action.
/// </summary>
/// <param name="Operation">The change that was made.</param>
/// <param name="JobId">The affected job.</param>
/// <param name="IsPaused">The job's state after the change.</param>
public sealed record AssistantActionResultOutput(AssistantJobOperation Operation, string JobId, bool IsPaused);
