namespace MyProject.Application.Tenancy;

/// <summary>Owner controls for the workspace selected by the request.</summary>
public interface IWorkspaceSettings
{
    /// <summary>Updates the display name after revalidating the admitted owner.</summary>
    /// <param name="tenantId">Workspace selected by the route.</param>
    /// <param name="expectedMembershipId">Membership that opened the form. Never a source of authority.</param>
    /// <param name="name">Trimmed workspace display name.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>Outcome of the write.</returns>
    Task<WorkspaceWriteOutcome> RenameAsync(Guid tenantId, Guid expectedMembershipId, string name,
        CancellationToken cancellationToken = default);
}

/// <summary>Display name rules shared by workspace creation and editing.</summary>
public static class WorkspaceName
{
    /// <summary>Maximum display length stored in the directory.</summary>
    public const int MaxLength = 128;

    /// <summary>Checks a trimmed single-line name before storage.</summary>
    /// <param name="value">Candidate display name.</param>
    /// <returns>Whether the value is suitable for the directory.</returns>
    public static bool IsValid(string? value) =>
        value is { Length: > 0 and <= MaxLength } && value.Trim().Length == value.Length
        && !value.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029');
}
