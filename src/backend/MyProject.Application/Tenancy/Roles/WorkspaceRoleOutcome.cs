namespace MyProject.Application.Tenancy.Roles;

/// <summary>
/// What a workspace role operation reports. The first four match <see cref="WorkspaceWriteOutcome"/>; the rest are
/// only reported to a caller whose owner authority was revalidated in the same transaction.
/// </summary>
public enum WorkspaceRoleOutcome
{
    /// <summary>The read completed or the change committed. An edit that matched the current state commits nothing.</summary>
    Success,

    /// <summary>The session or the caller's workspace authority is gone, as for <see cref="WorkspaceWriteOutcome.Missing"/>.</summary>
    Missing,

    /// <summary>The caller is an active member, but not an owner or not through the admitted membership.</summary>
    Forbidden,

    /// <summary>A lock wait reached the limit before any commit was attempted. Nothing changed.</summary>
    Busy,

    /// <summary>No role with the identifier exists in the routed workspace.</summary>
    NotFound,

    /// <summary>The role changed since the caller saw it. Nothing changed; reload and decide again.</summary>
    Stale,

    /// <summary>Another role in the workspace already uses the normalized name.</summary>
    NameTaken,

    /// <summary>At least one membership holds the role, so it cannot be deleted.</summary>
    Assigned,

    /// <summary>The name is unusable, or a grant is unknown, not available to workspace roles or repeated.</summary>
    Invalid,

    /// <summary>A raise needs verified holders.</summary>
    HoldersNotVerified,

    /// <summary>The selected gap cannot accommodate another level.</summary>
    NoRoom
}
