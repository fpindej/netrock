namespace MyProject.Infrastructure.Tenancy.Directory;

/// <summary>Both ends of an assignment must belong to the same workspace.</summary>
internal sealed class WorkspaceRoleAssignment
{
    public required Guid TenantId { get; init; }
    public required Guid MembershipId { get; init; }
    public required Guid RoleId { get; init; }
}
