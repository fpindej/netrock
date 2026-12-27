namespace MyProject.Application.Tenancy;

/// <summary>What a workspace write reports to its caller. None of them discloses why access is missing.</summary>
public enum WorkspaceWriteOutcome
{
    /// <summary>The change committed.</summary>
    Success,

    /// <summary>
    /// The session is no longer current, or the caller has no active authority in the workspace: unknown, inactive,
    /// suspended, frozen, locked account or removed membership. Never distinguishes these from a workspace that
    /// does not exist.
    /// </summary>
    Missing,

    /// <summary>
    /// The caller is an active member, but not through the membership the operation was admitted with, or the
    /// operation's rule rejects the current authority.
    /// </summary>
    Forbidden,

    /// <summary>A lock wait reached the limit before any commit was attempted. Nothing changed.</summary>
    Busy
}
