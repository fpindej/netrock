using MyProject.Application.Features.Assistant.Tools.Dtos;
using MyProject.Shared;

namespace MyProject.Application.Features.Assistant.Tools;

/// <summary>
/// User-triggered assistant tools: typed, bounded reads of recurring jobs and explicitly approved pause or resume
/// actions. Nothing here contacts the provider, reserves quota or sends tool output to a model.
/// <para>
/// Every call resolves the user and the single-tenant scope on the server and requires the environment opt-in
/// (<c>Assistant:AllowTools</c>, plus <c>Assistant:AllowActions</c> for actions), an available assistant with the
/// runtime switch on, and the caller's assistant and jobs permissions, rechecked each time.
/// </para>
/// </summary>
public interface IAssistantToolService
{
    /// <summary>Lists recurring jobs as safe projections, at most <see cref="AssistantJobListOutput.MaxJobs"/>.</summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The jobs, or why the tool is unavailable.</returns>
    Task<Result<AssistantJobListOutput>> ListJobsAsync(CancellationToken cancellationToken);

    /// <summary>Reads one recurring job and its recent runs without error text or payloads.</summary>
    /// <param name="jobId">The recurring job identifier.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The job, or why it cannot be read.</returns>
    Task<Result<AssistantJobDetailOutput>> GetJobAsync(string jobId, CancellationToken cancellationToken);

    /// <summary>
    /// Proposes pausing or resuming a recurring job and issues a single-use approval bound to the caller, the scope,
    /// the operation, the job, its current state, the assistant connection revision and an expiry. Replaces the
    /// caller's earlier outstanding proposal.
    /// </summary>
    /// <param name="jobId">The recurring job identifier.</param>
    /// <param name="operation">The proposed change.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The proposal with its approval token, or why it cannot be proposed.</returns>
    Task<Result<AssistantActionProposalOutput>> ProposeJobActionAsync(
        string jobId, AssistantJobOperation operation, CancellationToken cancellationToken);

    /// <summary>
    /// Consumes an approval atomically and, when it still matches the arguments, the scope, the connection revision
    /// and the job's state, performs the action with the caller's job permissions.
    /// </summary>
    /// <param name="input">The approval token and the exact operation and job it was issued for.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The job's state after the action, or why it was rejected.</returns>
    Task<Result<AssistantActionResultOutput>> ConfirmJobActionAsync(
        AssistantActionConfirmInput input, CancellationToken cancellationToken);

    /// <summary>Discards the caller's own outstanding approval. Succeeds when there is none.</summary>
    /// <param name="approvalToken">The approval token.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Success, or why the caller cannot cancel.</returns>
    Task<Result> CancelJobActionAsync(string approvalToken, CancellationToken cancellationToken);
}
