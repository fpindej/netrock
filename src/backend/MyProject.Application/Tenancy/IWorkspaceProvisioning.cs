namespace MyProject.Application.Tenancy;

/// <summary>
/// Platform operator decisions about workspace ownership offers and workspace suspension. None of them confers
/// membership, grants or data access on the operator or the nominee. Every call revalidates the caller's session,
/// recent verified sign-in and platform operator authority under lock, at the moment of the write.
/// </summary>
public interface IWorkspaceProvisioning
{
    /// <summary>
    /// Read a page of operational metadata. Requires live operator authority. No members or grants are returned.
    /// </summary>
    /// <param name="pageNumber">One-based page number.</param>
    /// <param name="pageSize">Entries per page, up to 100.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>Access outcome and, only on success, the requested page.</returns>
    Task<(OwnerOfferOutcome Outcome, WorkspaceCatalog? Page)> ListAsync(int pageNumber, int pageSize,
        CancellationToken cancellationToken = default);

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
    /// The workspace status is never changed. An owner's pending transfer is never shown to or named by the operator: it
    /// counts as no offer and is replaced only by a recovery offer, because no owner can accept or withdraw it then.
    /// </summary>
    /// <param name="tenantId">The workspace, chosen by the operator.</param>
    /// <param name="nomineeUserId">The verified account that must accept. Never the caller.</param>
    /// <param name="expected">The offer the operator last saw, or explicitly none. Any other state is a conflict.</param>
    /// <param name="cancellationToken">Cancels work before the commit. The commit itself is not cancellable.</param>
    /// <returns>The outcome, with the new offer identifier on success.</returns>
    Task<OwnerOfferResult> IssueOwnerOfferAsync(Guid tenantId, Guid nomineeUserId, ExpectedOwnerOffer expected,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Withdraws the exact owner offer the operator last saw, expired or not. Never an owner's transfer, which is a
    /// conflict.
    /// </summary>
    /// <param name="tenantId">The workspace, chosen by the operator.</param>
    /// <param name="offerId">The offer to withdraw. A replaced or accepted offer is a conflict.</param>
    /// <param name="cancellationToken">Cancels work before the commit. The commit itself is not cancellable.</param>
    /// <returns>The outcome, with the withdrawn offer identifier on success.</returns>
    Task<OwnerOfferResult> CancelOwnerOfferAsync(Guid tenantId, Guid offerId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Suspends an active workspace, which closes it to every member while its data, memberships, roles and offers
    /// stay unchanged. Commits a permanent platform audit event with the change or nothing at all.
    /// </summary>
    /// <param name="tenantId">The workspace, chosen by the operator. It must be active now.</param>
    /// <param name="cancellationToken">Cancels work before the commit. The commit itself is not cancellable.</param>
    /// <returns>The outcome, with the workspace identifier on success.</returns>
    Task<OwnerOfferResult> SuspendWorkspaceAsync(Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Resumes a suspended workspace. Only the suspension is lifted: a pending workspace stays pending, and a workspace
    /// without a recoverable owner stays closed to every member until its ownership is recovered. Memberships, roles
    /// and offers stay unchanged. Commits a permanent platform audit event with the change or nothing at all.
    /// </summary>
    /// <param name="tenantId">The workspace, chosen by the operator. It must be suspended now.</param>
    /// <param name="cancellationToken">Cancels work before the commit. The commit itself is not cancellable.</param>
    /// <returns>The outcome, with the workspace identifier on success.</returns>
    Task<OwnerOfferResult> ResumeWorkspaceAsync(Guid tenantId, CancellationToken cancellationToken = default);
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
/// <param name="OfferId">
/// The issued or withdrawn offer, also its audit event identifier for an issued offer. Never set for a suspension or
/// resumption.
/// </param>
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
    /// The offer is not the expected one, or the workspace state does not permit the decision: an offer while it has a
    /// recoverable owner, a suspension unless it is active, or a resumption unless it is suspended.
    /// </summary>
    Conflict,

    /// <summary>A lock wait reached the limit before any commit was attempted. Nothing changed.</summary>
    Busy
}

/// <summary>Operational metadata for one page in the platform directory.</summary>
public sealed record WorkspaceCatalog(bool Multiple, int TotalCount, IReadOnlyList<WorkspaceCatalogEntry> Items);

/// <summary>A workspace and its pending decision, including expired offers which a replacement must name.</summary>
public sealed record WorkspaceCatalogEntry(Guid Id, string Name, string Status, Guid? OfferId, DateTime? OfferExpiresAt);
