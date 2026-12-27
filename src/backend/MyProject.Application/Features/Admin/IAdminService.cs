using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Features.Audit.Dtos;
using MyProject.Shared;

namespace MyProject.Application.Features.Admin;

/// <summary>
/// Provides administrative operations for managing users and roles.
/// <para>
/// All mutation operations require a <c>callerUserId</c> parameter to enforce role hierarchy
/// and self-action protection at the service layer. The caller must have a strictly higher
/// role rank than the target user (see <see cref="MyProject.Application.Identity.Constants.AppRoles"/>).
/// </para>
/// </summary>
public interface IAdminService
{
    /// <summary>
    /// Gets a paginated list of all users, optionally filtered by a search term or to pending invitations.
    /// </summary>
    /// <param name="pageNumber">The page number (1-based).</param>
    /// <param name="pageSize">The number of items per page.</param>
    /// <param name="canViewPii">
    /// Whether the caller may see PII (<c>platform.users.view_pii</c>). When false, the search matches only
    /// first and last name and the default order follows names, so neither the result count nor the
    /// order reveals a user's email.
    /// </param>
    /// <param name="search">
    /// Optional search term. Matches first and last name, and the username (the email) only when
    /// <paramref name="canViewPii"/> is true.
    /// </param>
    /// <param name="sort">The order of the list, or <c>null</c> for the default order.</param>
    /// <param name="pendingInvitationsOnly">
    /// Whether to list only users an administrator invited who have not set a password or linked an external login
    /// yet. An expired invitation link still counts, because the account keeps waiting for its user.
    /// </param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A paginated list of users with admin-level details.</returns>
    Task<AdminUserListOutput> GetUsersAsync(int pageNumber, int pageSize, bool canViewPii, string? search = null,
        AdminUserSort? sort = null, bool pendingInvitationsOnly = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a single user by ID with full admin-level details.
    /// </summary>
    /// <param name="userId">The user ID.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The user details, or a failure if not found.</returns>
    Task<Result<AdminUserOutput>> GetUserByIdAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets what the caller may do with a user's roles and account: how their ranks compare, the
    /// roles the user holds (each with whether the caller may remove it and why not) and the roles
    /// the caller may assign (each with whether and why not). Computed by the same rules
    /// <see cref="AssignRoleAsync"/> and <see cref="RemoveRoleAsync"/> enforce, over the caller's
    /// and the user's authority in the platform scope.
    /// </summary>
    /// <param name="callerUserId">The ID of the user viewing the assignment.</param>
    /// <param name="userId">The target user ID.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The role assignment, or a not-found failure when the user does not exist.</returns>
    Task<Result<UserRoleAssignmentOutput>> GetUserRoleAssignmentAsync(Guid callerUserId, Guid userId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Assigns a role to a user. The caller must have a strictly higher role rank than the target user,
    /// and can only assign roles below their own rank. The caller must also hold every permission the
    /// role effectively grants, for every role including system roles (whose permission sets can change
    /// at runtime) - preventing indirect privilege escalation.
    /// </summary>
    /// <param name="callerUserId">The ID of the admin performing the action.</param>
    /// <param name="userId">The target user ID.</param>
    /// <param name="input">The role assignment input.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>Success or failure with an error message.</returns>
    Task<Result> AssignRoleAsync(Guid callerUserId, Guid userId, AssignRoleInput input,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Assigns a role, identified by its stable id, to a user. Enforces exactly the rules of
    /// <see cref="AssignRoleAsync"/>; the role is resolved once by id and every check and the write
    /// key on that id, so a concurrent rename can never redirect the assignment to another role.
    /// </summary>
    /// <param name="callerUserId">The ID of the admin performing the action.</param>
    /// <param name="userId">The target user ID.</param>
    /// <param name="roleId">The ID of the role to assign.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>Success, a not-found failure when no role has this id, or the failures of
    /// <see cref="AssignRoleAsync"/>.</returns>
    Task<Result> AssignRoleByIdAsync(Guid callerUserId, Guid userId, Guid roleId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a role from a user. The caller must have a strictly higher role rank than the target user,
    /// and cannot remove roles at or above their own rank.
    /// </summary>
    /// <param name="callerUserId">The ID of the admin performing the action.</param>
    /// <param name="userId">The target user ID.</param>
    /// <param name="role">The role name to remove.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>Success or failure with an error message.</returns>
    Task<Result> RemoveRoleAsync(Guid callerUserId, Guid userId, string role,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Removes a role, identified by its stable id, from a user. Enforces exactly the rules of
    /// <see cref="RemoveRoleAsync"/>, including the platform-operator lockout guard; the role is
    /// resolved once by id and every check and the delete key on that id.
    /// </summary>
    /// <param name="callerUserId">The ID of the admin performing the action.</param>
    /// <param name="userId">The target user ID.</param>
    /// <param name="roleId">The ID of the role to remove.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>Success, a not-found failure when no role has this id, or the failures of
    /// <see cref="RemoveRoleAsync"/>.</returns>
    Task<Result> RemoveRoleByIdAsync(Guid callerUserId, Guid userId, Guid roleId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Locks another account. Each attempt verifies the caller holds <c>platform.users.manage</c>
    /// and outranks the target. Lockout, session revocation and the audit record commit
    /// together. The account holder receives an email after commit.
    /// </summary>
    /// <param name="callerUserId">The ID of the admin performing the action.</param>
    /// <param name="userId">The target user ID.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>Success or failure with an error message.</returns>
    Task<Result> LockUserAsync(Guid callerUserId, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Unlocks a non-operator account and clears failed attempts in the same transaction as the audit.
    /// The caller must hold platform.users.manage and outrank the target. Previous sessions remain revoked.
    /// </summary>
    /// <param name="callerUserId">The ID of the admin performing the action.</param>
    /// <param name="userId">The target user ID.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>Success or failure with an error message.</returns>
    Task<Result> UnlockUserAsync(Guid callerUserId, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Permanently deletes a user account. The caller must have a strictly higher role rank
    /// than the target user and cannot delete themselves.
    /// </summary>
    /// <param name="callerUserId">The ID of the admin performing the action.</param>
    /// <param name="userId">The target user ID.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>Success or failure with an error message.</returns>
    Task<Result> DeleteUserAsync(Guid callerUserId, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Manually verifies a user's email address. The caller must have a strictly higher role rank
    /// than the target user.
    /// </summary>
    /// <param name="callerUserId">The ID of the admin performing the action.</param>
    /// <param name="userId">The target user ID.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>Success or failure with an error message.</returns>
    Task<Result> VerifyEmailAsync(Guid callerUserId, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Sends a password reset email to a user on behalf of an admin. The caller must have a strictly
    /// higher role rank than the target user.
    /// </summary>
    /// <param name="callerUserId">The ID of the admin performing the action.</param>
    /// <param name="userId">The target user ID.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>Success or failure with an error message.</returns>
    Task<Result> SendPasswordResetAsync(Guid callerUserId, Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Disables two-factor authentication for a user. The caller must have a strictly higher role rank
    /// than the target user and cannot disable their own 2FA from the admin panel.
    /// Revokes all sessions, rotates the security stamp, and sends a notification email.
    /// </summary>
    /// <param name="callerUserId">The ID of the admin performing the action.</param>
    /// <param name="userId">The target user ID.</param>
    /// <param name="reason">Optional reason for disabling 2FA.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>Success or failure with an error message.</returns>
    Task<Result> DisableTwoFactorAsync(Guid callerUserId, Guid userId, string? reason,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a new user account and sends an invitation email with a password reset link.
    /// </summary>
    /// <param name="callerUserId">The ID of the admin performing the action.</param>
    /// <param name="input">The user creation input containing email and optional name fields.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The new user's ID on success, or a failure with an error message.</returns>
    Task<Result<Guid>> CreateUserAsync(Guid callerUserId, CreateUserInput input, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets all roles with user counts and what the caller may do with each (the same flags and lock
    /// reason as the role detail), ordered by rank, highest first, then by name (ordinal).
    /// </summary>
    /// <param name="callerUserId">The ID of the user viewing the roles.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A list of roles with the number of users in each.</returns>
    Task<IReadOnlyList<AdminRoleOutput>> GetRolesAsync(Guid callerUserId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Gets a paginated audit trail for a user: events the user performed and events that
    /// targeted the user account. Callers may always read their own trail; for anyone else the
    /// caller must have a strictly higher role rank than the target user.
    /// </summary>
    /// <param name="callerUserId">The ID of the user requesting the trail.</param>
    /// <param name="userId">The ID of the user whose trail to read.</param>
    /// <param name="pageNumber">The page number (1-based).</param>
    /// <param name="pageSize">The number of items per page.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>
    /// The audit events; a not-found failure when the user does not exist (including deleted
    /// users and ids of other entities); a forbidden failure when the caller does not outrank
    /// the target.
    /// </returns>
    Task<Result<AuditEventListOutput>> GetUserAuditTrailAsync(Guid callerUserId, Guid userId, int pageNumber,
        int pageSize, CancellationToken cancellationToken = default);
}
