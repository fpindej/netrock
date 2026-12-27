using MyProject.Shared;

namespace MyProject.Infrastructure.Identity.Services;

/// <summary>
/// Removing an operator account or assignment, or administratively locking an operator, must leave at
/// least one eligible platform operator.
/// <para>
/// A replacement needs confirmed email, no pending invitation and no administrative lock.
/// Temporary lockouts after failed sign-ins do not affect eligibility.
/// </para>
/// <para>
/// Every guarded transaction calls <see cref="SerializeOperatorChangesAsync"/> as its first statement,
/// so deletions, role removals and administrative locks decide one after another on committed state.
/// </para>
/// <para>
/// The guard is two-phase and both phases run inside the caller's transaction. A capture
/// method runs after the transaction opens and before the mutation, and fails fast when the
/// operation would remove the last operator; <see cref="RecheckAsync"/> runs after the mutation
/// and re-applies the same check, so two concurrent operations against the last two operators
/// cannot both succeed.
/// </para>
/// <para>
/// Delete and demote under SERIALIZABLE. Administrative lock and unlock use READ COMMITTED
/// so token revocation sees inserts committed while waiting for the account row. Always acquire
/// the table lock before taking a snapshot and repeat authorization on every retry.
/// </para>
/// </summary>
internal interface IPlatformOperatorGuard
{
    /// <summary>
    /// Waits until no other guarded transaction is open and blocks new ones until the caller's transaction
    /// ends. Must be the first statement of the transaction, on every attempt: a SERIALIZABLE snapshot
    /// is taken by the first query, and taking it only after this wait lets it include every guarded
    /// change committed while the caller waited. A READ COMMITTED caller sees those commits in every
    /// later statement. Does nothing on a non-relational provider.
    /// <para>
    /// Also bounds this wait and every later lock wait of the transaction. A wait that runs out throws an error
    /// matched by <see cref="PlatformOperatorGuard.IsLockTimeout"/>: catch it inside the execution strategy
    /// delegate and, unless a commit was already attempted, fail with a conflict the client may retry.
    /// </para>
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the wait.</param>
    /// <returns>A task that completes once the caller holds the gate.</returns>
    Task SerializeOperatorChangesAsync(CancellationToken cancellationToken);

    /// <summary>Whether the account currently holds a platform operator role, regardless of rank.</summary>
    Task<bool> IsOperatorAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Whether the account holds a platform operator role and would count as an eligible replacement: confirmed email,
    /// no pending invitation and no administrative lock. Temporary sign-in throttling is not considered.
    /// </summary>
    Task<bool> IsEligibleOperatorAsync(Guid userId, CancellationToken cancellationToken);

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
    /// Checks whether an administrative lock of the user may proceed, inside the caller's transaction
    /// and after <see cref="SerializeOperatorChangesAsync"/>. Fails with
    /// <paramref name="lastOperatorError"/> when the user holds a platform-operator role and no other
    /// eligible user does, whatever rank the operator role was given.
    /// </summary>
    /// <param name="userId">The user about to be locked.</param>
    /// <param name="lastOperatorError">The caller's error returned when the invariant would be violated.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>Success, or the failure.</returns>
    Task<Result> CheckAdministrativeLockAsync(Guid userId, Error lastOperatorError,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Re-verifies the invariant after the mutation, inside the caller's transaction. Returns the
    /// capture's error when no eligible operator other than the excluded user or assignment remains.
    /// </summary>
    /// <param name="capture">The capture taken before the mutation.</param>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>Success, or the capture's error.</returns>
    Task<Result> RecheckAsync(PlatformOperatorCapture capture, CancellationToken cancellationToken = default);
}
