using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Jobs.Dtos;
using MyProject.Shared;

namespace MyProject.Application.Features.Jobs;

/// <summary>
/// Provides query and management operations for Hangfire recurring jobs.
/// <para>
/// Used by the admin controller to expose job management through the API.
/// Job definitions themselves are registered at startup via
/// <c>UseJobScheduling()</c> in the middleware pipeline.
/// </para>
/// <para>
/// Each mutation (trigger, pause, resume, remove, restore) records a platform audit event with the
/// caller as the actor (metadata <c>authorityScope</c> = <see cref="AuditAuthorityScopes.Platform"/>),
/// written as soon as its change takes effect, before any later step that can still fail, so a mutation
/// that fails part-way is still attributed. Nothing is recorded for a mutation that fails before its first
/// change or for a no-op success.
/// </para>
/// <para>
/// Pause, resume, remove and restore are serialized per job across every API instance: a mutation that
/// overlaps another of the same job runs after it and sees its outcome, so a second removal of a job
/// returns not found and a resume that follows a removal cannot reschedule the removed job.
/// </para>
/// </summary>
public interface IJobManagementService
{
    /// <summary>
    /// Gets all registered recurring jobs.
    /// </summary>
    /// <returns>A list of recurring job summaries.</returns>
    Task<IReadOnlyList<RecurringJobOutput>> GetRecurringJobsAsync();

    /// <summary>
    /// Gets detailed information about a single recurring job, including recent execution history.
    /// </summary>
    /// <param name="jobId">The recurring job identifier.</param>
    /// <returns>The job details, or a failure if not found.</returns>
    Task<Result<RecurringJobDetailOutput>> GetRecurringJobDetailAsync(string jobId);

    /// <summary>
    /// Manually triggers an immediate execution of a recurring job and records an
    /// <see cref="AuditActions.AdminTriggerJob"/> audit event.
    /// </summary>
    /// <param name="callerUserId">The ID of the admin triggering the job, recorded as the audit actor.</param>
    /// <param name="jobId">The recurring job identifier.</param>
    /// <returns>Success or failure with an error message.</returns>
    Task<Result> TriggerJobAsync(Guid callerUserId, string jobId);

    /// <summary>
    /// Removes a recurring job from the scheduler and records an
    /// <see cref="AuditActions.AdminRemoveJob"/> audit event.
    /// </summary>
    /// <param name="callerUserId">The ID of the admin removing the job, recorded as the audit actor.</param>
    /// <param name="jobId">The recurring job identifier.</param>
    /// <returns>Success or failure with an error message.</returns>
    Task<Result> RemoveJobAsync(Guid callerUserId, string jobId);

    /// <summary>
    /// Pauses a recurring job by disabling its schedule and records an
    /// <see cref="AuditActions.AdminPauseJob"/> audit event. Pausing a job that is already paused
    /// succeeds without a change and records nothing.
    /// </summary>
    /// <param name="callerUserId">The ID of the admin pausing the job, recorded as the audit actor.</param>
    /// <param name="jobId">The recurring job identifier.</param>
    /// <returns>Success or failure with an error message.</returns>
    Task<Result> PauseJobAsync(Guid callerUserId, string jobId);

    /// <summary>
    /// Resumes a previously paused recurring job, restoring its original schedule, and records an
    /// <see cref="AuditActions.AdminResumeJob"/> audit event. Resuming a job that is not paused
    /// succeeds without a change and records nothing.
    /// </summary>
    /// <param name="callerUserId">The ID of the admin resuming the job, recorded as the audit actor.</param>
    /// <param name="jobId">The recurring job identifier.</param>
    /// <returns>Success or failure with an error message.</returns>
    Task<Result> ResumeJobAsync(Guid callerUserId, string jobId);

    /// <summary>
    /// Re-registers all recurring job definitions, restoring any jobs deleted from the dashboard,
    /// and records an <see cref="AuditActions.AdminRestoreJobs"/> audit event with the number of
    /// definitions re-registered and whether all of them were (<c>success</c>). A restore that fails
    /// part-way records the definitions re-registered before the failure with <c>success</c> false;
    /// one that fails before re-registering any records nothing. Paused jobs are re-registered with a
    /// disabled schedule to preserve their pause state.
    /// </summary>
    /// <param name="callerUserId">The ID of the admin restoring the jobs, recorded as the audit actor.</param>
    /// <returns>Success or failure with an error message.</returns>
    Task<Result> RestoreJobsAsync(Guid callerUserId);
}
