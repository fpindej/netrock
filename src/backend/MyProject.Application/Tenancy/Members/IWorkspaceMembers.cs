namespace MyProject.Application.Tenancy.Members;

/// <summary>
/// Owners govern all memberships. Verified delegates may change lower assignments and suspension within their grants. Only ordinary memberships other than the caller's own can be changed.
/// Nothing here changes an account, its sessions, ownership, global roles or another workspace.
/// </summary>
public interface IWorkspaceMembers
{
    /// <summary>Lists one page of the workspace's memberships after revalidating the admitted administrator in the same snapshot.</summary>
    /// <param name="tenantId">Workspace selected by the route.</param>
    /// <param name="expectedMembershipId">Membership that was admitted for the request. Never a source of authority.</param>
    /// <param name="pageNumber">One-based page number.</param>
    /// <param name="pageSize">Members per page, from 1 to <see cref="WorkspaceMemberLimits.MaxPageSize"/>.</param>
    /// <param name="cancellationToken">Cancels the read.</param>
    /// <returns>The page on <see cref="WorkspaceMemberOutcome.Success"/>, otherwise an empty page.</returns>
    Task<WorkspaceMemberList> ListAsync(Guid tenantId, Guid expectedMembershipId, int pageNumber, int pageSize,
        CancellationToken cancellationToken = default);

    /// <summary>Replaces a member's workspace roles when the membership still matches what the caller saw.</summary>
    /// <param name="tenantId">Workspace selected by the route.</param>
    /// <param name="expectedMembershipId">Membership that was admitted for the request. Never a source of authority.</param>
    /// <param name="membershipId">The target membership within the routed workspace.</param>
    /// <param name="expected">The membership's state as displayed to the caller.</param>
    /// <param name="roleIds">The complete new set of distinct roles of the routed workspace. Empty removes every role.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>Outcome of the write.</returns>
    Task<WorkspaceMemberOutcome> SetRolesAsync(Guid tenantId, Guid expectedMembershipId, Guid membershipId,
        WorkspaceMemberState expected, IReadOnlyList<Guid> roleIds, CancellationToken cancellationToken = default);

    /// <summary>Suspends a member's workspace access, keeping the membership and its roles.</summary>
    /// <param name="tenantId">Workspace selected by the route.</param>
    /// <param name="expectedMembershipId">Membership that was admitted for the request. Never a source of authority.</param>
    /// <param name="membershipId">The target membership within the routed workspace.</param>
    /// <param name="expected">The membership's state as displayed to the caller.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>Outcome of the write.</returns>
    Task<WorkspaceMemberOutcome> SuspendAsync(Guid tenantId, Guid expectedMembershipId, Guid membershipId,
        WorkspaceMemberState expected, CancellationToken cancellationToken = default);

    /// <summary>Restores a suspended member's workspace access with the roles the membership still holds.</summary>
    /// <param name="tenantId">Workspace selected by the route.</param>
    /// <param name="expectedMembershipId">Membership that was admitted for the request. Never a source of authority.</param>
    /// <param name="membershipId">The target membership within the routed workspace.</param>
    /// <param name="expected">The membership's state as displayed to the caller.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>Outcome of the write.</returns>
    Task<WorkspaceMemberOutcome> ResumeAsync(Guid tenantId, Guid expectedMembershipId, Guid membershipId,
        WorkspaceMemberState expected, CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a membership and every role assignment it holds. The account is untouched; rejoining creates a new
    /// membership that inherits nothing.
    /// </summary>
    /// <param name="tenantId">Workspace selected by the route.</param>
    /// <param name="expectedMembershipId">Membership that was admitted for the request. Never a source of authority.</param>
    /// <param name="membershipId">The target membership within the routed workspace.</param>
    /// <param name="expected">The membership's state as displayed to the caller.</param>
    /// <param name="cancellationToken">Cancels work before commit.</param>
    /// <returns>Outcome of the write. A repeated removal reports <see cref="WorkspaceMemberOutcome.NotFound"/>.</returns>
    Task<WorkspaceMemberOutcome> RemoveAsync(Guid tenantId, Guid expectedMembershipId, Guid membershipId,
        WorkspaceMemberState expected, CancellationToken cancellationToken = default);
}

/// <summary>Bounds that every member operation enforces.</summary>
public static class WorkspaceMemberLimits
{
    /// <summary>Largest page a member list returns.</summary>
    public const int MaxPageSize = 100;

    /// <summary>Most roles one membership can be given, and most role identifiers a state may carry.</summary>
    public const int MaxRoles = 64;
}

/// <summary>The state of a membership the caller last saw, used to refuse changes based on a stale view.</summary>
/// <param name="RoleIds">Workspace role identifiers as listed, in any order.</param>
/// <param name="IsSuspended">Suspension as listed.</param>
/// <param name="RoleRevision">The displayed role catalog revision. Required for delegated changes.</param>
public sealed record WorkspaceMemberState(IReadOnlyList<Guid> RoleIds, bool IsSuspended, string? RoleRevision = null);

/// <summary>
/// One membership of the workspace. Carries no account identifier: the membership identifier is local to the
/// workspace and never reused, so it cannot be correlated across workspaces.
/// </summary>
/// <param name="MembershipId">Immutable identifier within the workspace. A rejoin gets a new one.</param>
/// <param name="Email">The member's masked address after confirmation and account setup, otherwise null.</param>
/// <param name="IsOwner">Whether the membership holds ownership, even when that ownership is revoked or suspended.</param>
/// <param name="IsSuspended">Whether workspace access is suspended.</param>
/// <param name="RoleIds">Roles of this workspace assigned to the membership, in ascending order.</param>
/// <param name="CanManage">Whether the caller can edit assignments and suspension.</param>
/// <param name="CanGrantRoles">Whether the caller can add roles to this verified membership at read time.</param>
/// <param name="LockReason">Reason this membership is protected, if any.</param>
public sealed record WorkspaceMemberView(Guid MembershipId, string? Email, bool IsOwner, bool IsSuspended,
    IReadOnlyList<Guid> RoleIds, bool CanManage, bool CanGrantRoles, WorkspaceManagementLock? LockReason = null);

/// <summary>Result of listing members.</summary>
/// <param name="Outcome">Why the page may be empty.</param>
/// <param name="Members">Owners first, then by membership identifier.</param>
/// <param name="TotalCount">Memberships in the workspace, read in the same snapshot as the page. Zero unless the read succeeded.</param>
/// <param name="PageNumber">The page that was requested.</param>
/// <param name="PageSize">The page size that was requested.</param>
public sealed record WorkspaceMemberList(WorkspaceMemberOutcome Outcome, IReadOnlyList<WorkspaceMemberView> Members,
    int TotalCount, int PageNumber, int PageSize);
