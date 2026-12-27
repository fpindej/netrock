namespace MyProject.Application.Tenancy;

/// <summary>
/// Time-limited, read-only diagnostic access for a platform operator to one workspace. A grant is not
/// impersonation: it confers no membership, role, grant or workspace authority, and it exposes only aggregate
/// counts. Every grant is bound to the operator's current session and expires after
/// <see cref="WorkspaceSupportGrantLimits.Lifetime"/> with no extension. Each start, exit, revocation and expiry
/// commits a permanent platform audit event in the same transaction as the change, or nothing at all.
/// </summary>
public interface IWorkspaceSupportGrants
{
    /// <summary>
    /// Opens a grant for the caller's current session. Requires a current eligible platform operator with a recent
    /// verified sign-in, a workspace that is active or suspended (a frozen workspace included) and, in a one-workspace
    /// installation, the default workspace. A pending workspace is never reachable. The caller may hold one open
    /// grant at a time; an expired one is closed with its own audit event first.
    /// </summary>
    /// <param name="tenantId">The workspace, chosen by the operator.</param>
    /// <param name="reason">One of the fixed reasons. Free text is never accepted or stored.</param>
    /// <param name="cancellationToken">Cancels work before the commit. The commit itself is not cancellable.</param>
    /// <returns>The outcome, with the grant on success.</returns>
    Task<SupportGrantResult> StartAsync(Guid tenantId, SupportGrantReason reason,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Ends the caller's own grant by its exact identifier, from any current session of the holding account. Needs
    /// no recent sign-in: giving up access is never harder than holding it. An already expired grant is recorded as
    /// expired.
    /// </summary>
    /// <param name="grantId">The grant to end.</param>
    /// <param name="cancellationToken">Cancels work before the commit. The commit itself is not cancellable.</param>
    /// <returns>The outcome, with the grant on success.</returns>
    Task<SupportGrantResult> ExitAsync(Guid grantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ends another operator's grant by its exact identifier. Requires a current eligible platform operator with a
    /// recent verified sign-in. The caller's own grant is a conflict: use <see cref="ExitAsync"/>. An already expired
    /// grant is recorded as expired.
    /// </summary>
    /// <param name="grantId">The grant to revoke.</param>
    /// <param name="cancellationToken">Cancels work before the commit. The commit itself is not cancellable.</param>
    /// <returns>The outcome, with the grant on success.</returns>
    Task<SupportGrantResult> RevokeAsync(Guid grantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists every unexpired, unended grant for peer review. Requires a current eligible platform operator. Returns
    /// identifiers, the reason, the deadline and whether the caller's own session can read each grant's diagnostics,
    /// never workspace data or session identifiers.
    /// </summary>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>The access outcome and, only on success, the open grants by deadline.</returns>
    Task<(SupportGrantOutcome Outcome, IReadOnlyList<SupportGrantEntry>? Grants)> ListOpenAsync(
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads aggregate diagnostics for the workspace of the caller's open grant, only from the session that started
    /// it. Revalidates the session, operator authority, grant and installation mode in the same read-only snapshot on
    /// every call.
    /// </summary>
    /// <param name="grantId">The caller's open grant.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>The access outcome and, only on success, the diagnostics.</returns>
    Task<(SupportGrantOutcome Outcome, WorkspaceSupportDiagnostics? Diagnostics)> ReadDiagnosticsAsync(Guid grantId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Trusted system maintenance, for example at startup: closes every grant that has passed its deadline with an
    /// expiry audit event per grant, in one transaction. Never called on behalf of a request.
    /// </summary>
    /// <param name="cancellationToken">Cancels work before the commit. The commit itself is not cancellable.</param>
    /// <returns>How many grants were closed.</returns>
    Task<int> CloseExpiredAsync(CancellationToken cancellationToken = default);
}

/// <summary>Fixed limits of a support grant.</summary>
public static class WorkspaceSupportGrantLimits
{
    /// <summary>Hard lifetime of a grant from its start. Never extended. The database enforces it too.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);
}

/// <summary>Why an operator needs diagnostic access. Fixed values only, so no free text can carry personal data.</summary>
public enum SupportGrantReason
{
    /// <summary>A workspace member or owner asked the platform for help.</summary>
    SupportRequest,

    /// <summary>The workspace may need owner recovery.</summary>
    OwnerRecovery,

    /// <summary>A suspected security incident affects the workspace.</summary>
    SecurityIncident,

    /// <summary>A suspension or resumption decision needs the workspace's current state.</summary>
    LifecycleReview
}

/// <summary>How a grant ended.</summary>
public enum SupportGrantEndReason
{
    /// <summary>The holder exited.</summary>
    Exited,

    /// <summary>Another operator revoked it.</summary>
    Revoked,

    /// <summary>The deadline passed.</summary>
    Expired
}

/// <summary>What a support grant operation reports. Identifiers are set only on success.</summary>
/// <param name="Outcome">The single committed or rejected attempt.</param>
/// <param name="GrantId">The grant, which is also the identifier of its start audit event.</param>
/// <param name="TenantId">The grant's workspace.</param>
/// <param name="ExpiresAt">The grant's fixed deadline (UTC, exclusive).</param>
public sealed record SupportGrantResult(SupportGrantOutcome Outcome, Guid? GrantId = null, Guid? TenantId = null,
    DateTime? ExpiresAt = null);

/// <summary>Why a support grant operation did or did not commit. Nothing is written unless it succeeds.</summary>
public enum SupportGrantOutcome
{
    /// <summary>The change and its audit event committed together, or the read succeeded.</summary>
    Success,

    /// <summary>The caller's session is missing, revoked, expired, stale or its account is locked.</summary>
    Unauthenticated,

    /// <summary>The caller is not an eligible platform operator now.</summary>
    Forbidden,

    /// <summary>The caller is an eligible operator, but the session's verified sign-in is missing or too old.</summary>
    ReauthenticationRequired,

    /// <summary>The installation has not cut over to workspaces, or its mode does not serve the workspace.</summary>
    Unavailable,

    /// <summary>
    /// The workspace or grant does not exist for the caller: unknown, pending, ended, expired, held by another
    /// account or, for diagnostics, started from another session.
    /// </summary>
    Missing,

    /// <summary>The caller already holds an open grant, or tried to revoke their own grant.</summary>
    Conflict,

    /// <summary>A lock wait reached the limit before any commit was attempted. Nothing changed.</summary>
    Busy
}

/// <summary>An open grant, for peer review.</summary>
/// <param name="Id">The grant, also its start audit event.</param>
/// <param name="OperatorUserId">The holding operator.</param>
/// <param name="TenantId">The workspace.</param>
/// <param name="Reason">The fixed reason.</param>
/// <param name="StartedAt">Start (UTC).</param>
/// <param name="ExpiresAt">Fixed deadline (UTC, exclusive).</param>
/// <param name="CanInspect">
/// <c>true</c> only when the caller is the holder, calls from the session that started the grant, and the
/// installation serves its workspace: exactly when <see cref="IWorkspaceSupportGrants.ReadDiagnosticsAsync"/> would
/// succeed in the same snapshot. Another session of the same account sees <c>false</c>.
/// </param>
public sealed record SupportGrantEntry(Guid Id, Guid OperatorUserId, Guid TenantId, SupportGrantReason Reason,
    DateTime StartedAt, DateTime ExpiresAt, bool CanInspect);

/// <summary>
/// Aggregate state of one workspace. Never names, identifiers or details of members, roles, invitations, contacts,
/// audit payloads or assistant data.
/// </summary>
/// <param name="GrantId">The grant this snapshot was read under.</param>
/// <param name="TenantId">The workspace.</param>
/// <param name="Name">The workspace display name, as the operator catalog shows it.</param>
/// <param name="Status">Lifecycle status: Active or Suspended.</param>
/// <param name="ExpiresAt">The grant's fixed deadline (UTC, exclusive).</param>
/// <param name="MemberCount">Every membership, suspended ones included.</param>
/// <param name="SuspendedMemberCount">Suspended memberships, owners included.</param>
/// <param name="OwnerCount">Owner memberships, suspended ones included.</param>
/// <param name="SuspendedOwnerCount">Suspended owner memberships.</param>
/// <param name="RecoverableOwnerCount">Owners who can keep the workspace open. Zero means it is frozen.</param>
public sealed record WorkspaceSupportDiagnostics(Guid GrantId, Guid TenantId, string Name, string Status,
    DateTime ExpiresAt, int MemberCount, int SuspendedMemberCount, int OwnerCount, int SuspendedOwnerCount,
    int RecoverableOwnerCount);
