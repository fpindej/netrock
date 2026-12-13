using MyProject.Application.Features.Admin.Dtos;
using MyProject.Shared;

namespace MyProject.Application.Features.Admin;

/// <summary>
/// Provides CRUD operations for roles and permission management.
/// <para>
/// System roles (Superuser, Admin, User) cannot be deleted or renamed. A platform operator role
/// (platform scope and grants all permissions; the Superuser) grants every permission through the
/// wildcard, so its permissions cannot be modified via this service.
/// </para>
/// <para>
/// Custom roles are always tenant-scope, and a tenant-scope role never grants a platform-scope
/// permission: such permissions cannot be assigned to it and are left out of what it reports.
/// </para>
/// <para>
/// Updating, deleting or setting the permissions of a role requires the caller's hierarchy rank
/// to be strictly above the role's rank (otherwise <c>roles_rank_insufficient</c>, 400) and the
/// caller to hold every permission the role grants (otherwise
/// <c>roles_target_permissions_unheld</c>, 403). Description-only edits of a role the caller
/// holds are exempt.
/// </para>
/// <para>
/// A custom role's rank can be set on create and update. The new rank must be at least <c>0</c>
/// and below every platform role's rank (otherwise <c>roles_rank_out_of_range</c>, 400) and
/// strictly below the caller's rank (otherwise <c>roles_rank_insufficient</c>, 400); rank
/// <c>0</c> on create is always allowed. A system role's rank cannot be changed
/// (<c>roles_system_role_rank_cannot_be_changed</c>, 400). Raising a role to a rank above
/// <c>0</c> requires every user holding it to have a verified email (otherwise
/// <c>roles_rank_requires_verified_holders</c>, 400), the same rule role assignment applies.
/// </para>
/// </summary>
public interface IRoleManagementService
{
    /// <summary>
    /// Gets detailed information about a single role, including its permissions, user count and
    /// what the caller may change on it (which also requires the <c>roles.manage</c> permission):
    /// the management flags, the first reason the role is locked to the caller, the permissions the
    /// caller lacks, the ranks the caller may set, whether raising the rank is blocked by an
    /// unverified holder, and the permissions the caller may grant the role.
    /// </summary>
    /// <param name="roleId">The role ID.</param>
    /// <param name="callerUserId">The ID of the user viewing the role.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The role details, or a failure if not found.</returns>
    Task<Result<RoleDetailOutput>> GetRoleDetailAsync(Guid roleId, Guid callerUserId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets the caller's own authority over roles in the current tenant scope: their rank, the roles
    /// they hold at that rank, whether they hold <c>roles.manage</c>, the ranks they may give a new
    /// role and the tenant rank ceiling. Never fails: a caller without roles has rank <c>0</c>.
    /// </summary>
    /// <param name="callerUserId">The ID of the user asking.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The caller's role authority.</returns>
    Task<CallerRoleAuthorityOutput> GetCallerAuthorityAsync(Guid callerUserId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a new custom role. The role starts tenant-scope with no permissions at the requested
    /// rank. At rank <c>0</c> no authority check beyond the endpoint permission applies; a higher
    /// rank must be strictly below the caller's rank and below every platform role's rank. Granting
    /// permissions goes through <see cref="SetRolePermissionsAsync"/>.
    /// </summary>
    /// <param name="input">The role name, optional description and rank.</param>
    /// <param name="callerUserId">The ID of the user performing the operation, recorded as the audit actor.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The new role's ID, or a failure if the name is taken or the rank is not allowed.</returns>
    Task<Result<Guid>> CreateRoleAsync(CreateRoleInput input, Guid callerUserId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates an existing role's name, description and/or rank.
    /// System roles cannot be renamed and their rank cannot be changed. Requires role authority
    /// (checked against the role's current rank) unless the edit changes only the description of a
    /// role the caller holds; a new rank must also be strictly below the caller's rank and below
    /// every platform role's rank. The audit event records a rename and a rank change with their
    /// previous values.
    /// </summary>
    /// <param name="roleId">The role ID.</param>
    /// <param name="input">The fields to update.</param>
    /// <param name="callerUserId">The ID of the user performing the operation.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>Success or failure with an error message.</returns>
    Task<Result> UpdateRoleAsync(Guid roleId, UpdateRoleInput input, Guid callerUserId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes a custom role. System roles and roles with assigned users cannot be deleted.
    /// Requires role authority.
    /// </summary>
    /// <param name="roleId">The role ID.</param>
    /// <param name="callerUserId">The ID of the user performing the operation.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>Success or failure with an error message.</returns>
    Task<Result> DeleteRoleAsync(Guid roleId, Guid callerUserId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces all permission claims on a role. Rotates security stamps for all users in the role
    /// in the same transaction. Cannot modify the permissions of a platform operator role
    /// (<c>roles_superuser_permissions_fixed</c>, 400). Requires role authority,
    /// platform-scope permissions cannot be assigned to a tenant-scope role
    /// (<c>roles_platform_permission_not_assignable</c>, 400), and callers cannot grant permissions
    /// they do not hold. When the role's users keep changing concurrently (for example failed
    /// sign-ins) through every save attempt, nothing is changed and the call fails with
    /// <c>roles_permissions_update_conflict</c> (400); the caller can retry.
    /// </summary>
    /// <param name="roleId">The role ID.</param>
    /// <param name="input">The new set of permissions.</param>
    /// <param name="callerUserId">The ID of the user performing the operation.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>Success or failure with an error message.</returns>
    Task<Result> SetRolePermissionsAsync(Guid roleId, SetRolePermissionsInput input,
        Guid callerUserId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the places the caller could move a role to, highest first, relative to the other roles:
    /// <c>Above</c> the top level, <c>SameAs</c> and <c>Below</c> each level, and <c>NoAuthority</c>
    /// (rank <c>0</c>) last. Each place reports whether the caller may move the role there, the first
    /// reason they may not, whether the role is already there, and how many other roles the move
    /// would shift to make room. The same rule decides <see cref="SetRolePositionAsync"/>, so every
    /// place reported as placeable is accepted. A platform-scope role has no places.
    /// </summary>
    /// <param name="roleId">The role to move.</param>
    /// <param name="callerUserId">The ID of the user asking.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The places, or a failure if the role is not found (<c>roles_role_not_found</c>, 404).</returns>
    Task<Result<RolePlacementsOutput>> GetRolePlacementsAsync(Guid roleId, Guid callerUserId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves a custom role relative to another role: onto the anchor's level (<c>SameAs</c>), onto a
    /// new level directly above or below it, or to rank <c>0</c> (<c>NoAuthority</c>). The server picks
    /// the rank; when no rank is free there, it shifts other roles the caller manages just enough to
    /// make room (down first, then up), never changing which of them outranks which.
    /// <para>
    /// The role must be a tenant custom role the caller manages (otherwise
    /// <c>roles_system_role_rank_cannot_be_changed</c> or <c>roles_rank_insufficient</c>, 400, or
    /// <c>roles_target_permissions_unheld</c>, 403); the anchor must be another tenant role
    /// (<c>roles_position_anchor_not_found</c>, 400; an anchor equal to the route id is refused
    /// earlier by the controller with <c>validation_failed</c>, 400); the place must be below the caller's rank
    /// (<c>roles_rank_insufficient</c>, 400) and inside the tenant rank range
    /// (<c>roles_rank_out_of_range</c>, 400, never reached while every stored tenant rank is valid);
    /// raising the role needs every holder verified (<c>roles_rank_requires_verified_holders</c>, 400);
    /// and room must be possible (<c>roles_position_no_room</c>, 400). A place where the role already is changes nothing. When
    /// the roles keep changing concurrently, nothing is changed and the call fails with
    /// <c>roles_position_conflict</c> (400); the caller can retry. Every changed role is audited.
    /// </para>
    /// </summary>
    /// <param name="roleId">The role to move.</param>
    /// <param name="input">The anchor and the placement.</param>
    /// <param name="callerUserId">The ID of the user performing the operation.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The role's new rank and the shifted roles, or a failure with an error message.</returns>
    Task<Result<RolePositionOutput>> SetRolePositionAsync(Guid roleId, SetRolePositionInput input,
        Guid callerUserId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns all available permissions grouped by category, with each category's scope.
    /// </summary>
    /// <returns>The permission groups.</returns>
    IReadOnlyList<PermissionGroupOutput> GetAllPermissions();
}
