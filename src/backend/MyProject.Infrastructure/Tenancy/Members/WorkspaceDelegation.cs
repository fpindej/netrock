using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy.Members;
using MyProject.Application.Tenancy.Roles;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Infrastructure.Tenancy.Members;

/// <summary>One local decision for both displayed locks and changes under the workspace lock.</summary>
internal sealed class WorkspaceDelegation(WorkspaceAuthority actor, IReadOnlyList<WorkspaceRoleView> catalog)
{
    private readonly Dictionary<Guid, WorkspaceRoleView> _roles = catalog.ToDictionary(r => r.Id);
    private readonly WorkspaceRoleView[] _delegations = catalog.Where(r => actor.DelegatingRoleIds.Contains(r.Id)
        && r.Permissions.Contains(AppPermissions.WorkspaceMembers.Manage)).ToArray();

    /// <summary>Every existing and proposed role must independently pass the same ceiling.</summary>
    internal WorkspaceManagementLock? RoleLock(WorkspaceRoleView role)
    {
        if (actor.IsOwner)
        {
            return null;
        }
        if (!actor.CanManageMembers)
        {
            return WorkspaceManagementLock.OwnerOnly;
        }
        if (role.Permissions.Contains(AppPermissions.WorkspaceMembers.Manage))
        {
            return WorkspaceManagementLock.Delegation;
        }
        if (role.Rank >= actor.DelegationRank)
        {
            return WorkspaceManagementLock.Level;
        }
        // One explicit delegation must cover the whole role. Personal grants and a second,
        // weaker delegation cannot be combined to pass on a more powerful bundle.
        return _delegations.Any(d => d.Rank > role.Rank && role.Permissions.All(d.Permissions.Contains))
            ? null : WorkspaceManagementLock.Grants;
    }

    /// <summary>Checks the full set, including unchanged roles on a suspended member.</summary>
    internal WorkspaceManagementLock? MemberLock(Guid targetId, bool owner, bool protectedMembership, IEnumerable<Guid> roleIds)
    {
        if (targetId == actor.MembershipId)
        {
            return WorkspaceManagementLock.Self;
        }
        if (owner || !actor.CanManageMembers)
        {
            return WorkspaceManagementLock.OwnerOnly;
        }
        if (actor.IsOwner)
        {
            return null;
        }
        if (protectedMembership)
        {
            return WorkspaceManagementLock.OwnerOnly;
        }
        foreach (var id in roleIds.Order())
        {
            if (!_roles.TryGetValue(id, out var role))
            {
                return WorkspaceManagementLock.OwnerOnly;
            }
            if (RoleLock(role) is { } reason)
            {
                return reason;
            }
        }
        return null;
    }
}
