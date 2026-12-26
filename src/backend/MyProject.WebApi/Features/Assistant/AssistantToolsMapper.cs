using MyProject.Application.Features.Assistant.Tools.Dtos;
using MyProject.WebApi.Features.Assistant.Dtos.Tools;

namespace MyProject.WebApi.Features.Assistant;

/// <summary>
/// Maps between assistant tool Application DTOs and WebApi DTOs.
/// </summary>
internal static class AssistantToolsMapper
{
    /// <summary>Maps a job projection to its response.</summary>
    public static AssistantJobResponse ToResponse(this AssistantJobOutput output) => new()
    {
        Id = output.Id,
        Cron = output.Cron,
        IsPaused = output.IsPaused,
        NextExecution = output.NextExecution,
        LastExecution = output.LastExecution,
        LastRunOutcome = output.LastRunOutcome,
        NextRetryAt = output.NextRetryAt
    };

    /// <summary>Maps the job list to its response.</summary>
    public static AssistantJobListResponse ToResponse(this AssistantJobListOutput output) => new()
    {
        Jobs = output.Jobs.Select(job => job.ToResponse()).ToList(),
        Truncated = output.Truncated
    };

    /// <summary>Maps a job and its recent runs to their response.</summary>
    public static AssistantJobDetailResponse ToResponse(this AssistantJobDetailOutput output) => new()
    {
        Job = output.Job.ToResponse(),
        RecentRuns = output.RecentRuns.Select(run => new AssistantJobRunResponse
        {
            Status = run.Status,
            StartedAt = run.StartedAt,
            DurationMs = run.Duration is { } duration ? (long)duration.TotalMilliseconds : null
        }).ToList()
    };

    /// <summary>Maps a proposal to its response.</summary>
    public static AssistantActionProposalResponse ToResponse(this AssistantActionProposalOutput output) => new()
    {
        ApprovalToken = output.ApprovalToken,
        Operation = output.Operation,
        JobId = output.JobId,
        IsPaused = output.IsPaused,
        ExpiresAt = output.ExpiresAt
    };

    /// <summary>Maps an action outcome to its response.</summary>
    public static AssistantActionResultResponse ToResponse(this AssistantActionResultOutput output) => new()
    {
        Operation = output.Operation,
        JobId = output.JobId,
        IsPaused = output.IsPaused
    };

    /// <summary>Maps a confirmation request to the Application input.</summary>
    public static AssistantActionConfirmInput ToInput(this ConfirmJobActionRequest request) =>
        new(request.ApprovalToken, request.Operation, request.JobId);
}
