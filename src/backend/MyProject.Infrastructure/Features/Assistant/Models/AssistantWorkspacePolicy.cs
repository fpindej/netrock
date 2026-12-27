using MyProject.Application.Features.Assistant;

namespace MyProject.Infrastructure.Features.Assistant.Models;

/// <summary>
/// Nonsecret assistant restrictions an owner sets for one workspace. It narrows the deployment, never widens it:
/// a missing row inherits every deployment switch and limit, and the deployment's switches and limits always win at
/// runtime. Credentials, providers and models stay in the server catalog and local role grants.
/// </summary>
internal sealed class AssistantWorkspacePolicy
{
    /// <summary>Workspace the policy belongs to, also its key.</summary>
    public Guid TenantId { get; set; }

    /// <summary>Concurrency token, replaced on every change. Never <see cref="Guid.Empty"/>, which means no row.</summary>
    public Guid Revision { get; set; }

    /// <summary>Whether members may use the assistant in this workspace.</summary>
    public bool IsEnabled { get; set; }

    /// <summary>Whether members may use their personal keys in this workspace.</summary>
    public bool PersonalKeysEnabled { get; set; }

    /// <summary>Whether conversations in this workspace may be kept.</summary>
    public bool HistoryEnabled { get; set; }

    /// <summary>
    /// UTC daily request budget for the whole workspace, or <see cref="AssistantWorkspacePolicyValues.Inherit"/>.
    /// </summary>
    public int WorkspaceLimit { get; set; }

    /// <summary>
    /// UTC daily request budget per account in the workspace, or <see cref="AssistantWorkspacePolicyValues.Inherit"/>.
    /// </summary>
    public int MemberLimit { get; set; }
}
