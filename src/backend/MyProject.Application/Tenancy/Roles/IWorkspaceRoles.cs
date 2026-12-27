namespace MyProject.Application.Tenancy.Roles;

/// <summary>
/// Workspace roles are visible to owners and members with roles.view. Only ownership authorizes writes.
/// Ownership never synthesizes grants. Nothing here assigns roles, changes ranks or touches global roles.
/// </summary>
public interface IWorkspaceRoles
{
    /// <summary>Lists the workspace's roles after revalidating the admitted reader in the same snapshot.</summary>
    /// <param name="tenantId">Workspace selected by the route.</param>
    /// <param name="expectedMembershipId">Membership that was admitted for the request. Never a source of authority.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The roles and grantable permissions on <see cref="WorkspaceRoleOutcome.Success"/>, otherwise empty lists.</returns>
    Task<WorkspaceRoleList> ListAsync(Guid tenantId, Guid expectedMembershipId,
        CancellationToken cancellationToken = default);

    /// <summary>Creates a role at the lowest rank with exactly the requested workspace grants.</summary>
    /// <param name="tenantId">Workspace selected by the route.</param>
    /// <param name="expectedMembershipId">Membership that was admitted for the request. Never a source of authority.</param>
    /// <param name="name">Display name. Surrounding whitespace is trimmed.</param>
    /// <param name="permissions">Distinct workspace grants. Unknown or repeated codes reject the request.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>The outcome and, on success, the new role's identifier.</returns>
    Task<WorkspaceRoleCreated> CreateAsync(Guid tenantId, Guid expectedMembershipId, string name,
        IReadOnlyList<string> permissions, CancellationToken cancellationToken = default);

    /// <summary>Renames a role when its current state still matches what the caller saw.</summary>
    /// <param name="tenantId">Workspace selected by the route.</param>
    /// <param name="expectedMembershipId">Membership that was admitted for the request. Never a source of authority.</param>
    /// <param name="roleId">The role within the routed workspace.</param>
    /// <param name="expected">The role's state as displayed to the caller.</param>
    /// <param name="name">New display name. Surrounding whitespace is trimmed.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>Outcome of the write.</returns>
    Task<WorkspaceRoleOutcome> RenameAsync(Guid tenantId, Guid expectedMembershipId, Guid roleId,
        WorkspaceRoleState expected, string name, CancellationToken cancellationToken = default);

    /// <summary>Replaces a role's grants when its current state still matches what the caller saw.</summary>
    /// <param name="tenantId">Workspace selected by the route.</param>
    /// <param name="expectedMembershipId">Membership that was admitted for the request. Never a source of authority.</param>
    /// <param name="roleId">The role within the routed workspace.</param>
    /// <param name="expected">The role's state as displayed to the caller.</param>
    /// <param name="permissions">The complete new set of distinct workspace grants.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>Outcome of the write.</returns>
    Task<WorkspaceRoleOutcome> SetPermissionsAsync(Guid tenantId, Guid expectedMembershipId, Guid roleId,
        WorkspaceRoleState expected, IReadOnlyList<string> permissions, CancellationToken cancellationToken = default);

    /// <summary>Deletes a role that no membership holds when its state still matches what the caller saw.</summary>
    /// <param name="tenantId">Workspace selected by the route.</param>
    /// <param name="expectedMembershipId">Membership that was admitted for the request. Never a source of authority.</param>
    /// <param name="roleId">The role within the routed workspace.</param>
    /// <param name="expected">The role's state as displayed to the caller.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>Outcome of the write.</returns>
    Task<WorkspaceRoleOutcome> DeleteAsync(Guid tenantId, Guid expectedMembershipId, Guid roleId,
        WorkspaceRoleState expected, CancellationToken cancellationToken = default);
}

/// <summary>The state of a role the caller last saw, used to refuse edits based on a stale view.</summary>
/// <param name="Name">Display name exactly as listed.</param>
/// <param name="Permissions">Effective grants as listed, in any order.</param>
public sealed record WorkspaceRoleState(string Name, IReadOnlyList<string> Permissions);

/// <summary>One workspace-local role. Names, ranks and holder counts have no meaning outside the workspace.</summary>
/// <param name="Id">Immutable identifier within the workspace.</param>
/// <param name="Name">Display name, unique within the workspace after normalization.</param>
/// <param name="Rank">Hierarchy rank within the workspace. Never changed by these operations.</param>
/// <param name="Permissions">Effective workspace grants in ordinal order. Inert stored values are omitted.</param>
/// <param name="HolderCount">Memberships assigned the role. Only an unassigned role can be deleted.</param>
public sealed record WorkspaceRoleView(Guid Id, string Name, int Rank, IReadOnlyList<string> Permissions,
    int HolderCount);

/// <summary>Result of listing roles.</summary>
/// <param name="Outcome">Why the list may be empty.</param>
/// <param name="Roles">Roles ordered by rank descending, then name and identifier.</param>
/// <param name="GrantablePermissions">Every grant a workspace role may hold, in ordinal order. Empty for read-only access and failed reads.</param>
public sealed record WorkspaceRoleList(WorkspaceRoleOutcome Outcome, IReadOnlyList<WorkspaceRoleView> Roles,
    IReadOnlyList<string> GrantablePermissions);

/// <summary>Result of creating a role.</summary>
/// <param name="Outcome">Outcome of the write.</param>
/// <param name="RoleId">The new role on <see cref="WorkspaceRoleOutcome.Success"/>, otherwise null.</param>
public sealed record WorkspaceRoleCreated(WorkspaceRoleOutcome Outcome, Guid? RoleId);
