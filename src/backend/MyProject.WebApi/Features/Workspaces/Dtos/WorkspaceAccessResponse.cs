using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Workspaces.Dtos;

/// <summary>Current access to the selected workspace. Valid only for the requesting member.</summary>
public sealed class WorkspaceAccessResponse
{
    /// <summary>Workspace selected by the URL.</summary>
    public Guid TenantId { [UsedImplicitly] get; init; }

    /// <summary>Workspace display name. Names need not be unique.</summary>
    public required string Name { [UsedImplicitly] get; init; }

    /// <summary>Membership identity. Changes on rejoining the workspace.</summary>
    public Guid MembershipId { [UsedImplicitly] get; init; }

    /// <summary>Whether this member is an approved owner.</summary>
    public bool IsOwner { [UsedImplicitly] get; init; }

    /// <summary>Whether this member may open member administration. Individual actions need a fresh decision.</summary>
    public bool CanManageMembers { [UsedImplicitly] get; init; }

    /// <summary>Sorted effective workspace grants. Excludes global permissions.</summary>
    public required IReadOnlyList<string> Permissions { [UsedImplicitly] get; init; }
}
