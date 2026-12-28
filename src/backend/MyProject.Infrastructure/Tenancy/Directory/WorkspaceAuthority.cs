using System.Collections.Frozen;
using MyProject.Application.Tenancy;

namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>
/// One active membership's authority at the time of the read. Keep grants private so they
/// cannot be passed to a global permission check or copied into a claims principal.
/// </summary>
internal sealed class WorkspaceAuthority(Guid tenantId, string name, Guid userId, Guid membershipId, bool isOwner,
    int rank, FrozenSet<Guid> roleIds, FrozenSet<string> permissions)
{
    /// <summary>The workspace whose membership was checked.</summary>
    public Guid TenantId { get; } = tenantId;

    /// <summary>The authenticated account.</summary>
    public Guid UserId { get; } = userId;

    /// <summary>The current membership, distinct from any earlier membership.</summary>
    public Guid MembershipId { get; } = membershipId;

    /// <summary>An approved owner governs this workspace and receives its full local permission catalog.</summary>
    public bool IsOwner { get; } = isOwner;

    /// <summary>Whether this installation permits additional workspaces. Read with the membership.</summary>
    internal bool Multiple { get; init; }

    /// <summary>Highest assigned workspace rank, or zero without roles.</summary>
    public int Rank { get; } = rank;

    /// <summary>Highest role explicitly granting member administration to a verified account.</summary>
    internal int DelegationRank { get; init; }

    /// <summary>Only these assignments may supply grants for a delegation decision.</summary>
    internal FrozenSet<Guid> DelegatingRoleIds { get; init; } = FrozenSet<Guid>.Empty;

    /// <summary>Owners govern directly. Level zero never outranks another membership.</summary>
    internal bool CanManageMembers => IsOwner || DelegationRank > 0;

    /// <summary>Roles assigned to this membership in this workspace.</summary>
    public IReadOnlySet<Guid> RoleIds { get; } = roleIds;

    /// <summary>Projects the current member's display context without internal ranks or assignments.</summary>
    /// <returns>Detached workspace data for the caller's UI.</returns>
    public WorkspaceAccess ToAccess() =>
        new(TenantId, name, MembershipId, IsOwner, permissions.Order(StringComparer.Ordinal).ToArray(), CanManageMembers);

    /// <summary>Checks an exact grant for the requesting account and membership in the target workspace.</summary>
    /// <param name="workspaceId">Workspace targeted by the operation.</param>
    /// <param name="accountId">Account established by authentication.</param>
    /// <param name="memberId">Membership bound to the operation before revalidation. A rejoin must not revive the original operation.</param>
    /// <param name="permission">Required workspace permission.</param>
    /// <returns>True only for a matching identity with the requested grant.</returns>
    public bool HasPermission(Guid workspaceId, Guid accountId, Guid memberId, string permission)
        => TenantId == workspaceId && UserId == accountId && MembershipId == memberId && permissions.Contains(permission);
}
