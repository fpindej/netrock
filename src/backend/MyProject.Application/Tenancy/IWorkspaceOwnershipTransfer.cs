namespace MyProject.Application.Tenancy;

/// <summary>
/// An owner hands their own ownership to another member of the workspace selected by the request. The recipient accepts
/// through <see cref="IWorkspaceDirectory.AcceptAsync"/>. No platform operator takes part, and nothing is granted before
/// acceptance. Every call revalidates the caller's session and current ownership under lock, at the moment of the write.
/// </summary>
public interface IWorkspaceOwnershipTransfer
{
    /// <summary>Returns the current transfer for an owner, including expired transfers that may be replaced.</summary>
    Task<OwnershipTransferView> ReadAsync(Guid tenantId, Guid expectedMembershipId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Offers the caller's ownership to one existing, active, verified member. The workspace holds at most one offer:
    /// the caller replaces only their own transfer, or an expired or abandoned one, and never a platform nomination.
    /// </summary>
    /// <param name="tenantId">Workspace selected by the route.</param>
    /// <param name="expectedMembershipId">Owner membership that opened the form. Never a source of authority.</param>
    /// <param name="recipientMembershipId">The membership to promote. Never the caller's own.</param>
    /// <param name="expected">The offer the caller last saw, or explicitly none. Any other state is a conflict.</param>
    /// <param name="cancellationToken">Cancels work before the commit. The commit itself is not cancellable.</param>
    /// <returns>The outcome, with the new offer identifier on success.</returns>
    Task<OwnershipTransferResult> OfferAsync(Guid tenantId, Guid expectedMembershipId, Guid recipientMembershipId,
        ExpectedOwnerOffer expected, CancellationToken cancellationToken = default);

    /// <summary>Withdraws the caller's own pending transfer, expired or not.</summary>
    /// <param name="tenantId">Workspace selected by the route.</param>
    /// <param name="expectedMembershipId">Owner membership that opened the form. Never a source of authority.</param>
    /// <param name="offerId">The transfer to withdraw. A replaced, accepted or foreign offer is a conflict.</param>
    /// <param name="cancellationToken">Cancels work before the commit. The commit itself is not cancellable.</param>
    /// <returns>The outcome, with the withdrawn offer identifier on success.</returns>
    Task<OwnershipTransferResult> WithdrawAsync(Guid tenantId, Guid expectedMembershipId, Guid offerId,
        CancellationToken cancellationToken = default);
}

/// <summary>What an owner transfer decision reports. The identifier is set only on success.</summary>
/// <param name="Outcome">The single committed or rejected attempt.</param>
/// <param name="OfferId">The offered or withdrawn transfer, also the identifier of its workspace receipt.</param>
public sealed record OwnershipTransferResult(OwnershipTransferOutcome Outcome, Guid? OfferId = null);

/// <summary>Why an owner transfer decision did or did not commit. Nothing is written unless it succeeds.</summary>
public enum OwnershipTransferOutcome
{
    /// <summary>The decision and its workspace receipt committed together.</summary>
    Success,

    /// <summary>
    /// The session is no longer current, or the caller has no active authority in the workspace. Never distinguishes
    /// these from a workspace that does not exist.
    /// </summary>
    Missing,

    /// <summary>
    /// The caller is an active member, but not through the expected membership, or is not an owner.
    /// </summary>
    Forbidden,

    /// <summary>Issuing or replacing an offer requires a recent verified sign-in. Withdrawal is still allowed.</summary>
    ReauthenticationRequired,

    /// <summary>
    /// The recipient membership is the caller's, unknown in this workspace, suspended, already an owner, or its account
    /// is unverified, invited or administratively locked. Never says which.
    /// </summary>
    RecipientIneligible,

    /// <summary>
    /// The offer is not the expected one, or belongs to someone else: a platform nomination, another owner's live
    /// transfer, or, on withdrawal, any offer other than the caller's own transfer.
    /// </summary>
    Conflict,

    /// <summary>A lock wait reached the limit before any commit was attempted. Nothing changed.</summary>
    Busy
}

/// <summary>Only a successful owner read may include a transfer.</summary>
public sealed record OwnershipTransferView(OwnershipTransferOutcome Outcome, PendingOwnershipTransfer? Transfer = null);

/// <summary>The offer an owner can review. Uses workspace membership IDs only.</summary>
public sealed record PendingOwnershipTransfer(Guid Id, Guid RecipientMembershipId, DateTime ExpiresAt,
    bool CanWithdraw, bool CanReplace);
