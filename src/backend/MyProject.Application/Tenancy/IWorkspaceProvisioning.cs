namespace MyProject.Application.Tenancy;

/// <summary>
/// Platform operator decisions about workspace ownership offers. None of them confers membership, grants or data
/// access on the operator or the nominee. Every call revalidates the caller's session, recent verified sign-in and
/// platform operator authority under lock, at the moment of the write.
/// </summary>
public interface IWorkspaceProvisioning
{
    /// <summary>
    /// Creates another workspace in the pending state, with a time-limited first owner offer to a verified account.
    /// Requires explicitly enabled multiple workspaces. The server generates the workspace and offer identifiers.
    /// </summary>
    /// <param name="name">Trimmed display name that passes <see cref="WorkspaceName.IsValid"/>.</param>
    /// <param name="nomineeUserId">The verified account that must accept. Never the caller.</param>
    /// <param name="cancellationToken">Cancels work before the commit. The commit itself is not cancellable.</param>
    /// <returns>The outcome, with both identifiers on success.</returns>
    Task<OwnerOfferResult> CreatePendingWorkspaceAsync(string name, Guid nomineeUserId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Issues or reissues the single owner offer of an existing workspace. A pending workspace gets a first owner
    /// offer. An active or suspended workspace gets a recovery offer, and only while it has no recoverable owner.
    /// The workspace status is never changed.
    /// </summary>
    /// <param name="tenantId">The workspace, chosen by the operator.</param>
    /// <param name="nomineeUserId">The verified account that must accept. Never the caller.</param>
    /// <param name="expected">The offer the operator last saw, or explicitly none. Any other state is a conflict.</param>
    /// <param name="cancellationToken">Cancels work before the commit. The commit itself is not cancellable.</param>
    /// <returns>The outcome, with the new offer identifier on success.</returns>
    Task<OwnerOfferResult> IssueOwnerOfferAsync(Guid tenantId, Guid nomineeUserId, ExpectedOwnerOffer expected,
        CancellationToken cancellationToken = default);

    /// <summary>Withdraws the exact owner offer the operator last saw, expired or not.</summary>
    /// <param name="tenantId">The workspace, chosen by the operator.</param>
    /// <param name="offerId">The offer to withdraw. A replaced or accepted offer is a conflict.</param>
    /// <param name="cancellationToken">Cancels work before the commit. The commit itself is not cancellable.</param>
    /// <returns>The outcome, with the withdrawn offer identifier on success.</returns>
    Task<OwnerOfferResult> CancelOwnerOfferAsync(Guid tenantId, Guid offerId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// The offer state an operator decision was made against. There is no default: callers must state either
/// <see cref="None"/> or one exact offer.
/// </summary>
public sealed class ExpectedOwnerOffer
{
    private ExpectedOwnerOffer(Guid? offerId) => OfferId = offerId;

    /// <summary>The workspace must hold no offer at all, expired ones included.</summary>
    public static ExpectedOwnerOffer None { get; } = new(null);

    /// <summary>The exact offer, or <c>null</c> for <see cref="None"/>.</summary>
    public Guid? OfferId { get; }

    /// <summary>The workspace must hold exactly this offer, expired or not.</summary>
    /// <param name="offerId">A nonempty offer identifier.</param>
    /// <returns>The precondition.</returns>
    /// <exception cref="ArgumentException">The identifier is empty.</exception>
    public static ExpectedOwnerOffer Exactly(Guid offerId) => offerId == Guid.Empty
        ? throw new ArgumentException("An expected offer needs a nonempty identifier.", nameof(offerId))
        : new ExpectedOwnerOffer(offerId);
}

/// <summary>What an operator ownership decision reports. Identifiers are set only on success.</summary>
/// <param name="Outcome">The single committed or rejected attempt.</param>
/// <param name="TenantId">The affected workspace.</param>
/// <param name="OfferId">The issued or withdrawn offer, also its audit event identifier for an issued offer.</param>
public sealed record OwnerOfferResult(OwnerOfferOutcome Outcome, Guid? TenantId = null, Guid? OfferId = null);

/// <summary>Why an operator ownership decision did or did not commit. Nothing is written unless it succeeds.</summary>
public enum OwnerOfferOutcome
{
    /// <summary>The decision and its audit event committed together.</summary>
    Success,

    /// <summary>The caller's session is missing, revoked, expired, stale or its account is locked.</summary>
    Unauthenticated,

    /// <summary>The caller is not an eligible platform operator now.</summary>
    Forbidden,

    /// <summary>The caller is an eligible operator, but the session's verified sign-in is missing or too old.</summary>
    ReauthenticationRequired,

    /// <summary>
    /// The installation has not cut over to workspaces, or the decision needs explicitly enabled multiple
    /// workspaces and they are not.
    /// </summary>
    Unavailable,

    /// <summary>The workspace does not exist.</summary>
    Missing,

    /// <summary>
    /// The nominee is the caller, unknown, unverified, invited, administratively locked, suspended in the workspace
    /// or an owner of it already.
    /// </summary>
    NomineeIneligible,

    /// <summary>
    /// The offer is not the expected one, or the workspace state does not permit an offer: it has a recoverable
    /// owner.
    /// </summary>
    Conflict,

    /// <summary>A lock wait reached the limit before any commit was attempted. Nothing changed.</summary>
    Busy
}
