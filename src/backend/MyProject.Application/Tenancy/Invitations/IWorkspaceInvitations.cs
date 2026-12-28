namespace MyProject.Application.Tenancy.Invitations;

/// <summary>
/// Workspace-only invitations. An active owner invites an exact email into one workspace, optionally with one local
/// role. The owner never learns whether an account uses that email, and nothing here searches accounts, reveals an
/// account identifier, changes global account state or grants ownership. The addressed verified account sees the
/// invitation in its own inbox and joins only by accepting the exact terms it was shown, once.
/// </summary>
public interface IWorkspaceInvitations
{
    /// <summary>Issues an ordinary invitation without a catalog revision. Delegation requires the revision overload.</summary>
    Task<WorkspaceInvitationIssued> IssueAsync(Guid tenantId, Guid expectedMembershipId, string email, Guid? roleId,
        CancellationToken cancellationToken = default);

    /// <summary>Invites an email into the routed workspace for 72 hours after revalidating the admitted owner under lock.</summary>
    /// <param name="tenantId">Workspace selected by the route.</param>
    /// <param name="expectedMembershipId">Membership that was admitted for the request. Never a source of authority.</param>
    /// <param name="email">The recipient's exact email address.</param>
    /// <param name="roleId">A role of the routed workspace granted on acceptance, or null for none.</param>
    /// <param name="roleRevision">The displayed catalog revision. Required when inviting a delegate.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>
    /// The outcome and, on success, the invitation identifier. Success never depends on whether, or how, an account
    /// uses the email.
    /// </returns>
    Task<WorkspaceInvitationIssued> IssueAsync(Guid tenantId, Guid expectedMembershipId, string email, Guid? roleId,
        string? roleRevision, CancellationToken cancellationToken);

    /// <summary>Lists the routed workspace's unexpired invitations for the admitted owner.</summary>
    /// <param name="tenantId">Workspace selected by the route.</param>
    /// <param name="expectedMembershipId">Membership that was admitted for the request. Never a source of authority.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The invitations on <see cref="WorkspaceInvitationOutcome.Success"/>, otherwise an empty list.</returns>
    Task<WorkspaceInvitationList> ListAsync(Guid tenantId, Guid expectedMembershipId,
        CancellationToken cancellationToken = default);

    /// <summary>Revokes one invitation of the routed workspace, expired or not.</summary>
    /// <param name="tenantId">Workspace selected by the route.</param>
    /// <param name="expectedMembershipId">Membership that was admitted for the request. Never a source of authority.</param>
    /// <param name="invitationId">The invitation within the routed workspace.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>Outcome of the write.</returns>
    Task<WorkspaceInvitationOutcome> RevokeAsync(Guid tenantId, Guid expectedMembershipId, Guid invitationId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists unexpired invitations addressed to the signed-in verified account.</summary>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>Invitation snapshots only. Acceptance still requires a live decision under lock.</returns>
    Task<IReadOnlyList<ReceivedWorkspaceInvitation>> ListMineAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Accepts an invitation addressed to the signed-in account after rechecking the recipient, the inviting owner,
    /// the workspace and the role. Consent must repeat the workspace and role the recipient was shown.
    /// </summary>
    /// <param name="invitationId">Exact invitation shown to the signed-in account.</param>
    /// <param name="consent">The terms the recipient explicitly agreed to.</param>
    /// <param name="cancellationToken">Cancels waits before commit.</param>
    /// <returns>
    /// <see cref="WorkspaceInvitationOutcome.Success"/>, <see cref="WorkspaceInvitationOutcome.Busy"/>, or
    /// <see cref="WorkspaceInvitationOutcome.Missing"/> for any absent, expired, mismatched or ineligible invitation.
    /// </returns>
    Task<WorkspaceInvitationOutcome> AcceptAsync(Guid invitationId, WorkspaceInvitationConsent consent,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// What an invitation operation reports. The first four match <see cref="WorkspaceWriteOutcome"/>; the rest are only
/// reported to a caller whose owner authority was revalidated in the same transaction.
/// </summary>
public enum WorkspaceInvitationOutcome
{
    /// <summary>The read completed or the change committed.</summary>
    Success,

    /// <summary>The session, the caller's authority or the invitation is gone. Never says which.</summary>
    Missing,

    /// <summary>The caller is an active member, but not an owner or not through the admitted membership.</summary>
    Forbidden,

    /// <summary>A lock wait reached the limit before any commit was attempted. Nothing changed.</summary>
    Busy,

    /// <summary>No invitation or role with the identifier exists in the routed workspace.</summary>
    NotFound,

    /// <summary>An unexpired invitation for the address still matches its issuing owner and role snapshot.</summary>
    Duplicate,

    /// <summary>The email is unusable or is the inviting owner's own address.</summary>
    Invalid,

    /// <summary>The selected role changed before the invitation could be issued.</summary>
    Stale
}

/// <summary>The result of an issuance.</summary>
/// <param name="Outcome">What happened.</param>
/// <param name="InvitationId">The new invitation on success, otherwise null.</param>
public sealed record WorkspaceInvitationIssued(WorkspaceInvitationOutcome Outcome, Guid? InvitationId);

/// <summary>The owner's view of pending invitations.</summary>
/// <param name="Outcome">Whether the caller could read them.</param>
/// <param name="Invitations">Unexpired invitations, soonest deadline first.</param>
public sealed record WorkspaceInvitationList(WorkspaceInvitationOutcome Outcome,
    IReadOnlyList<PendingWorkspaceInvitation> Invitations);

/// <summary>An invitation as its workspace owners see it. It never says whether the address belongs to an account.</summary>
/// <param name="Id">Invitation identifier.</param>
/// <param name="NormalizedEmail">The invited address as the owner entered it, normalized.</param>
/// <param name="RoleId">The role granted on acceptance, if any.</param>
/// <param name="RoleName">That role's name at issuance.</param>
/// <param name="ExpiresAt">Exclusive deadline in UTC.</param>
public sealed record PendingWorkspaceInvitation(Guid Id, string NormalizedEmail, Guid? RoleId, string? RoleName,
    DateTime ExpiresAt);

/// <summary>Private inbox entry. An invitation confers no workspace authority until accepted.</summary>
/// <param name="Id">Invitation identifier.</param>
/// <param name="TenantId">Proposed workspace.</param>
/// <param name="WorkspaceName">Workspace name recorded at issuance.</param>
/// <param name="RoleId">The role granted on acceptance, if any.</param>
/// <param name="RoleName">That role's name at issuance.</param>
/// <param name="ExpiresAt">Exclusive deadline in UTC.</param>
public sealed record ReceivedWorkspaceInvitation(Guid Id, Guid TenantId, string WorkspaceName, Guid? RoleId,
    string? RoleName, DateTime ExpiresAt);

/// <summary>The terms a recipient agrees to. Both must match the invitation exactly.</summary>
/// <param name="TenantId">The workspace the recipient was shown.</param>
/// <param name="RoleId">The role the recipient was shown, or null for none.</param>
public sealed record WorkspaceInvitationConsent(Guid TenantId, Guid? RoleId);
