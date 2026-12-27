namespace MyProject.Application.Tenancy.Members;

/// <summary>
/// What a workspace member operation reports. The first four match <see cref="WorkspaceWriteOutcome"/>; the rest are
/// only reported to a caller whose owner authority was revalidated in the same transaction.
/// </summary>
public enum WorkspaceMemberOutcome
{
    /// <summary>The read completed or the change committed. A change that already holds records no receipt.</summary>
    Success,

    /// <summary>The session or the caller's workspace authority is gone, as for <see cref="WorkspaceWriteOutcome.Missing"/>.</summary>
    Missing,

    /// <summary>The caller is an active member, but not an owner or not through the admitted membership.</summary>
    Forbidden,

    /// <summary>A lock wait reached the limit before any commit was attempted. Nothing changed.</summary>
    Busy,

    /// <summary>No membership with the identifier exists in the routed workspace.</summary>
    NotFound,

    /// <summary>The membership changed since the caller saw it. Nothing changed; reload and decide again.</summary>
    Stale,

    /// <summary>
    /// The target is the caller's own membership or holds ownership, including a revoked or suspended owner.
    /// Owners are never managed through these operations.
    /// </summary>
    Protected,

    /// <summary>
    /// The paging is out of range, or a role identifier is empty, repeated, over the limit or not a role of the
    /// routed workspace.
    /// </summary>
    Invalid,

    /// <summary>The target account must finish setup before receiving additional roles.</summary>
    VerificationRequired
}
