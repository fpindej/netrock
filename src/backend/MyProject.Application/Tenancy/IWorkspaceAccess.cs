namespace MyProject.Application.Tenancy;

/// <summary>Projects the current admission for the workspace shell. Never authorizes writes.</summary>
public interface IWorkspaceAccess
{
    /// <summary>Returns the admitted membership only for its original account and route.</summary>
    /// <param name="tenantId">The routed workspace.</param>
    /// <param name="userId">The authenticated account.</param>
    /// <returns>The current view or null outside the matching admission.</returns>
    WorkspaceAccess? ForMember(Guid tenantId, Guid userId);
}

/// <summary>Display context for one admitted membership. Reload on navigation or access changes.</summary>
/// <param name="TenantId">The workspace selected by the URL.</param>
/// <param name="Name">Workspace display name. Names need not be unique.</param>
/// <param name="MembershipId">Changes if the member leaves and rejoins.</param>
/// <param name="IsOwner">Whether the member is an approved owner.</param>
/// <param name="Permissions">Effective workspace grants only, in ordinal order.</param>
/// <param name="CanManageMembers">Whether this membership may open member administration.</param>
public sealed record WorkspaceAccess(Guid TenantId, string Name, Guid MembershipId, bool IsOwner,
    IReadOnlyList<string> Permissions, bool CanManageMembers = false);
