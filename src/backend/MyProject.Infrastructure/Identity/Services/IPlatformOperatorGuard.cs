using MyProject.Shared;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// Enforces the platform-operator lockout invariant: no operation may leave zero users holding
/// a platform-operator role, otherwise nobody could administer the platform any more.
/// <para>
/// A remaining operator counts only when the account can recover the platform: its email is
/// confirmed and it has no pending invitation. An unconfirmed or still-invited operator
/// assignment never keeps another operator's deletion or role removal possible.
/// </para>
/// <para>
/// The guard is two-phase and both phases run inside the caller's transaction. A capture
/// method runs after the transaction opens and before the mutation, and fails fast when the
/// operation would remove the last operator; <see cref="RecheckAsync"/> runs after the mutation
/// and re-applies the same check, so two concurrent operations against the last two operators
/// cannot both succeed.
/// </para>
/// <para>
/// Callers own the transaction and must keep these requirements:
/// open it with <see cref="System.Data.IsolationLevel.Serializable"/> when
/// <c>Database.IsRelational()</c> (at READ COMMITTED a reader neither blocks on nor sees a
/// concurrent uncommitted delete of a different row, so both re-checks could pass), run it
/// inside the retrying execution strategy so a serialization failure re-runs the delegate, and
/// capture inside that transaction on every attempt. A capture taken before the transaction
/// (or reused across retries) is stale: if the target became an operator in between, the
/// recheck would be skipped and the last operator could be lost.
/// </para>
/// </summary>
internal interface IPlatformOperatorGuard
{
    /// <summary>
    /// Captures the lockout state before deleting a user. Call inside the caller's transaction. Fails with <paramref name="lastOperatorError"/>
    /// when the user holds a platform-operator role and no other eligible user does.
    /// </summary>
    /// <param name="userId">The user about to be deleted.</param>
    /// <param name="lastOperatorError">The caller's error returned when the invariant would be violated.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The capture to pass to <see cref="RecheckAsync"/>, or a failure.</returns>
    Task<Result<PlatformOperatorCapture>> CaptureForUserDeletionAsync(Guid userId, Error lastOperatorError,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Captures the lockout state before removing exactly one role assignment. Call inside the
    /// caller's transaction. Fails with
    /// <paramref name="lastOperatorError"/> when the role is a platform-operator role and no other
    /// operator assignment of an eligible user remains. A user holding two operator roles may drop
    /// one of them, provided that user is eligible.
    /// </summary>
    /// <param name="userId">The user losing the assignment.</param>
    /// <param name="roleId">The role being removed.</param>
    /// <param name="lastOperatorError">The caller's error returned when the invariant would be violated.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The capture to pass to <see cref="RecheckAsync"/>, or a failure.</returns>
    Task<Result<PlatformOperatorCapture>> CaptureForRoleRemovalAsync(Guid userId, Guid roleId,
        Error lastOperatorError, CancellationToken cancellationToken = default);

    /// <summary>
    /// Re-verifies the invariant after the mutation, inside the caller's transaction. Returns the
    /// capture's error when no eligible operator other than the excluded user or assignment remains.
    /// </summary>
    /// <param name="capture">The capture taken before the mutation.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>Success, or the capture's error.</returns>
    Task<Result> RecheckAsync(PlatformOperatorCapture capture, CancellationToken cancellationToken = default);
}
