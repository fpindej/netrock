namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>Both ends of an assignment must belong to the same workspace.</summary>
internal sealed class WorkspaceRoleAssignment
{
    /// <summary>Identifies a held role independently of the caller's row visibility.</summary>
    internal const string RoleConstraint = "FK_WorkspaceRoleAssignments_Role";

    /// <summary>Workspace that owns this record.</summary>
    public required Guid TenantId { get; init; }

    /// <summary>Membership receiving the role.</summary>
    public required Guid MembershipId { get; init; }

    /// <summary>Role within the same workspace.</summary>
    public required Guid RoleId { get; init; }

    /// <summary>Account incident acknowledged when assigned. Later incidents invalidate delegation only.</summary>
    public Guid? DelegationApprovedAfterLockId { get; init; }
}
