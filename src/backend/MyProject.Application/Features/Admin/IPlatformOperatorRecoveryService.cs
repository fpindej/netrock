using MyProject.Application.Features.Admin.Dtos;
using MyProject.Shared;

namespace MyProject.Application.Features.Admin;

/// <summary>
/// Peer recovery of an administratively locked platform operator, separate from ordinary account unlock.
/// <para>
/// The caller is always the account and session of the validated access token of the current request, never a
/// value from the request. The caller must be another platform operator with confirmed email, no pending invitation,
/// no administrative lock, the current security stamp, and a session whose local verified sign-in is less than
/// 15 minutes old. Refreshing a session does not renew that proof, and external sign-ins supply none. Temporary
/// sign-in throttling does not count, so an outsider cannot use it to block recovery.
/// </para>
/// </summary>
public interface IPlatformOperatorRecoveryService
{
    /// <summary>
    /// Lists the other platform operators under an administrative lock, with the ID of each current lock.
    /// The caller must be eligible to recover them.
    /// </summary>
    /// <param name="cancellationToken">A token to cancel the operation.</param>
    /// <returns>The locked operators ordered by lock time, then user ID, or the caller's eligibility failure.</returns>
    Task<Result<IReadOnlyList<LockedPlatformOperatorOutput>>> GetLockedOperatorsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Releases the administrative lock <paramref name="lockId"/> of the platform operator <paramref name="userId"/>
    /// and records one permanent audit event naming the caller, the operator and the lock, in one transaction.
    /// The operator's revoked sessions stay revoked; they sign in again normally.
    /// </summary>
    /// <param name="userId">The locked platform operator.</param>
    /// <param name="lockId">The current lock of that operator, from <see cref="GetLockedOperatorsAsync"/>.</param>
    /// <param name="cancellationToken">A token to cancel the operation before it commits.</param>
    /// <returns>Success, or why the recovery was refused. Nothing changes on failure.</returns>
    Task<Result> RecoverAsync(Guid userId, Guid lockId, CancellationToken cancellationToken = default);
}
