namespace MyProject.Application.Features.Assistant;

/// <summary>
/// Owner controls for the assistant in the workspace selected by the request. The policy only narrows what the
/// deployment allows; it holds no secrets and never selects providers or models.
/// </summary>
public interface IAssistantWorkspacePolicyService
{
    /// <summary>Reads the policy after revalidating the admitted owner in the same snapshot.</summary>
    /// <param name="tenantId">Workspace selected by the route.</param>
    /// <param name="expectedMembershipId">Membership that was admitted for the request. Never a source of authority.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The policy on <see cref="AssistantWorkspacePolicyOutcome.Success"/>, otherwise null.</returns>
    Task<AssistantWorkspacePolicyRead> GetAsync(Guid tenantId, Guid expectedMembershipId,
        CancellationToken cancellationToken = default);

    /// <summary>Replaces the policy when the caller saw the current revision.</summary>
    /// <param name="tenantId">Workspace selected by the route.</param>
    /// <param name="expectedMembershipId">Membership that opened the form. Never a source of authority.</param>
    /// <param name="expectedRevision">The revision the caller read, <see cref="Guid.Empty"/> for the inherited defaults.</param>
    /// <param name="values">The complete new policy.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>The outcome and, on success, the current revision.</returns>
    Task<AssistantWorkspacePolicyRead> UpdateAsync(Guid tenantId, Guid expectedMembershipId, Guid expectedRevision,
        AssistantWorkspacePolicyValues values, CancellationToken cancellationToken = default);
}

/// <summary>What a workspace assistant policy operation reports. None of them discloses why access is missing.</summary>
public enum AssistantWorkspacePolicyOutcome
{
    /// <summary>The read completed or the change committed. A write that matched the current policy commits nothing.</summary>
    Success,

    /// <summary>The session or the caller's workspace authority is gone, or the workspace does not exist.</summary>
    Missing,

    /// <summary>The caller is an active member, but not an owner or not through the admitted membership.</summary>
    Forbidden,

    /// <summary>A lock wait reached the limit before any commit was attempted. Nothing changed.</summary>
    Busy,

    /// <summary>The policy changed since the caller read it. Nothing changed; reload and decide again.</summary>
    Stale,

    /// <summary>A limit is outside the accepted range.</summary>
    Invalid
}

/// <summary>A workspace assistant policy. Null limits inherit the deployment's limit.</summary>
/// <param name="IsEnabled">Whether members may use the assistant here, when the deployment allows it.</param>
/// <param name="PersonalKeysEnabled">Whether members may use personal keys here, when the deployment allows them.</param>
/// <param name="HistoryEnabled">Whether conversations may be kept here, when the deployment keeps them.</param>
/// <param name="WorkspaceLimit">UTC daily request budget for the workspace, from 0 to <see cref="MaxLimit"/>.</param>
/// <param name="MemberLimit">UTC daily request budget per account in the workspace, from 0 to <see cref="MaxLimit"/>.</param>
public sealed record AssistantWorkspacePolicyValues(bool IsEnabled, bool PersonalKeysEnabled, bool HistoryEnabled,
    int? WorkspaceLimit, int? MemberLimit)
{
    /// <summary>The largest explicit limit, the same bound as the deployment limits.</summary>
    public const int MaxLimit = 1_000_000;

    /// <summary>
    /// Stored value of a limit that inherits the deployment's. Above every explicit limit, so taking the minimum with
    /// the deployment limit needs no special case.
    /// </summary>
    public const int Inherit = int.MaxValue;

    /// <summary>The policy of a workspace without a stored row: everything on, every limit inherited.</summary>
    public static AssistantWorkspacePolicyValues Default { get; } = new(true, true, true, null, null);

    /// <summary>Whether every limit is absent or within 0 to <see cref="MaxLimit"/>.</summary>
    public bool IsValid => WorkspaceLimit is null or >= 0 and <= MaxLimit && MemberLimit is null or >= 0 and <= MaxLimit;
}

/// <summary>Result of a policy read or write.</summary>
/// <param name="Outcome">Why the policy may be absent.</param>
/// <param name="Revision">Current revision, <see cref="Guid.Empty"/> while the defaults are inherited.</param>
/// <param name="Values">Current policy on success, otherwise null.</param>
/// <param name="WorkspaceCeiling">Maximum daily workspace budget under the current installation policy.</param>
/// <param name="MemberCeiling">Maximum daily per-account budget under the current installation policy.</param>
public sealed record AssistantWorkspacePolicyRead(AssistantWorkspacePolicyOutcome Outcome, Guid Revision,
    AssistantWorkspacePolicyValues? Values, int WorkspaceCeiling, int MemberCeiling);
