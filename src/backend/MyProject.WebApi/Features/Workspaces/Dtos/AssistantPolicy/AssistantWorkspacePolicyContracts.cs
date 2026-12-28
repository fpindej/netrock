using System.Text.Json.Serialization;
using MyProject.Application.Features.Assistant;

namespace MyProject.WebApi.Features.Workspaces.Dtos.AssistantPolicy;

/// <summary>Complete replacement for the workspace assistant policy, based on the revision the owner read.</summary>
/// <param name="ExpectedMembershipId">Must match the owner membership returned with the policy.</param>
/// <param name="ExpectedRevision">Revision returned with the policy, the empty UUID while defaults are inherited.</param>
/// <param name="IsEnabled">Whether members may use the assistant here, when the deployment allows it.</param>
/// <param name="PersonalKeysEnabled">Whether members may use personal keys here, when the deployment allows them.</param>
/// <param name="HistoryEnabled">Whether conversations may be kept here, when the deployment keeps them.</param>
/// <param name="WorkspaceLimit">UTC daily request budget for the workspace, or null to inherit the deployment limit.</param>
/// <param name="MemberLimit">UTC daily request budget per member, or null to inherit the deployment limit.</param>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record UpdateAssistantWorkspacePolicyRequest(
    [property: JsonRequired] Guid ExpectedMembershipId,
    [property: JsonRequired] Guid ExpectedRevision,
    [property: JsonRequired] bool IsEnabled,
    [property: JsonRequired] bool PersonalKeysEnabled,
    [property: JsonRequired] bool HistoryEnabled,
    [property: JsonRequired] int? WorkspaceLimit,
    [property: JsonRequired] int? MemberLimit)
{
    internal AssistantWorkspacePolicyValues ToValues() =>
        new(IsEnabled, PersonalKeysEnabled, HistoryEnabled, WorkspaceLimit, MemberLimit);
}

/// <summary>
/// The workspace assistant policy. It only narrows the deployment: deployment switches and limits always win.
/// </summary>
/// <param name="MembershipId">Owner membership to send back with a change.</param>
/// <param name="Revision">Revision to send back with a change, the empty UUID while defaults are inherited.</param>
/// <param name="IsEnabled">Whether members may use the assistant here, when the deployment allows it.</param>
/// <param name="PersonalKeysEnabled">Whether members may use personal keys here, when the deployment allows them.</param>
/// <param name="HistoryEnabled">Whether conversations may be kept here, when the deployment keeps them.</param>
/// <param name="WorkspaceLimit">UTC daily request budget for the workspace, or null when the deployment limit applies.</param>
/// <param name="MemberLimit">UTC daily request budget per member, or null when the deployment limit applies.</param>
/// <param name="WorkspaceCeiling">Maximum daily workspace budget after platform restrictions.</param>
/// <param name="MemberCeiling">Maximum daily per-account budget after platform restrictions.</param>
public sealed record AssistantWorkspacePolicyResponse(Guid MembershipId, Guid Revision, bool IsEnabled,
    bool PersonalKeysEnabled, bool HistoryEnabled, int? WorkspaceLimit, int? MemberLimit,
    int WorkspaceCeiling, int MemberCeiling)
{
    /// <summary>Deployment opt-in for saved chats, independent of workspace policy and member grants.</summary>
    public bool DeploymentHistoryEnabled { get; init; }
}
