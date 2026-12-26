namespace MyProject.Application.Features.Assistant.Tools.Dtos;

/// <summary>
/// One recent run of a job, without its background job id or exception text.
/// </summary>
/// <param name="Status">"Succeeded" or "Failed".</param>
/// <param name="StartedAt">When the run finished in that state, or null.</param>
/// <param name="Duration">How long it took, or null.</param>
public sealed record AssistantJobRunOutput(string Status, DateTimeOffset? StartedAt, TimeSpan? Duration);
