using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using MyProject.Application.Features.Audit;
using MyProject.Application.Identity;
using MyProject.Infrastructure.Tenancy;
using MyProject.WebApi.Features.Audit;
using MyProject.WebApi.Features.Audit.Dtos.ListAuditEvents;
using MyProject.WebApi.Features.Users.Dtos;
using MyProject.WebApi.Features.Users.Dtos.DeleteAccount;
using MyProject.WebApi.Features.Users.Dtos.UploadAvatar;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Users;

/// <summary>
/// Controller for managing user profiles and information.
/// </summary>
[ApiController]
[Route("api/[controller]")]
[Authorize]
[Tags("Users")]
public class UsersController(IUserService userService, IAuditService auditService, IUserContext userContext) : ControllerBase
{
    /// <summary>
    /// Gets the current authenticated user's information.
    /// </summary>
    /// <remarks>
    /// Roles and permissions are account-level: only platform-scope roles and the platform-scope permissions they
    /// grant, read fresh on every call. Workspace roles and grants are never included.
    /// </remarks>
    /// <returns>User information if authenticated</returns>
    /// <response code="200">Returns user information</response>
    /// <response code="400">If the account no longer exists (user_not_found)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated, or user_not_authenticated when the session carries no user ID)</response>
    [RequestScope(RequestScopeKind.Account)]
    [HttpGet("me")]
    [ProducesResponseType(typeof(UserResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<UserResponse>> GetCurrentUser(CancellationToken cancellationToken)
    {
        var userResult = await userService.GetCurrentUserAsync(cancellationToken);

        if (!userResult.IsSuccess)
        {
            return ProblemFactory.Create(userResult.Error, userResult.ErrorType);
        }

        return Ok(userResult.Value.ToResponse());
    }

    /// <summary>
    /// Updates the current authenticated user's profile information.
    /// </summary>
    /// <param name="request">The profile update request</param>
    /// <returns>Updated user information</returns>
    /// <response code="200">Returns updated user information</response>
    /// <response code="400">If validation fails (validation_failed), the account no longer exists (user_not_found), the phone number is used by another account (user_phone_number_taken), or the update failed (user_update_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated, or user_not_authenticated when the session carries no user ID)</response>
    [RequestScope(RequestScopeKind.Account)]
    [HttpPatch("me")]
    [ProducesResponseType(typeof(UserResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<UserResponse>> UpdateCurrentUser(
        [FromBody] UpdateUserRequest request,
        CancellationToken cancellationToken)
    {
        var result = await userService.UpdateProfileAsync(request.ToInput(), cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Ok(result.Value.ToResponse());
    }

    /// <summary>
    /// Uploads or replaces the current user's avatar image.
    /// </summary>
    /// <remarks>
    /// The image is validated, resized to 512x512 max, and stored as WebP.
    /// </remarks>
    /// <param name="request">The avatar upload request containing the image file</param>
    /// <returns>Updated user information</returns>
    /// <response code="200">Avatar uploaded successfully</response>
    /// <response code="400">If validation fails (validation_failed), the account no longer exists (user_not_found), the image is too large (avatar_file_too_large), its format is not supported (avatar_unsupported_format), it could not be processed or saved (avatar_processing_failed), or the upload to storage failed (file_storage_upload_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated, or user_not_authenticated when the session carries no user ID)</response>
    [RequestScope(RequestScopeKind.Account)]
    [HttpPut("me/avatar")]
    [Consumes("multipart/form-data")]
    [RequestSizeLimit(5 * 1024 * 1024)]
    [ProducesResponseType(typeof(UserResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<UserResponse>> UploadAvatar(
        [FromForm] UploadAvatarRequest request,
        CancellationToken cancellationToken)
    {
        using var memoryStream = new MemoryStream();
        await request.File.CopyToAsync(memoryStream, cancellationToken);
        var imageData = memoryStream.ToArray();

        var result = await userService.UploadAvatarAsync(imageData, request.File.FileName, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Ok(result.Value.ToResponse());
    }

    /// <summary>
    /// Removes the current user's avatar image.
    /// </summary>
    /// <response code="200">Avatar removed successfully</response>
    /// <response code="400">If the account no longer exists (user_not_found), or the account could not be updated (avatar_processing_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated, or user_not_authenticated when the session carries no user ID)</response>
    [RequestScope(RequestScopeKind.Account)]
    [HttpDelete("me/avatar")]
    [ProducesResponseType(typeof(UserResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<UserResponse>> RemoveAvatar(CancellationToken cancellationToken)
    {
        var result = await userService.RemoveAvatarAsync(cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Ok(result.Value.ToResponse());
    }

    /// <summary>
    /// Gets the authenticated user's own avatar image.
    /// </summary>
    /// <param name="userId">The user ID</param>
    /// <returns>The avatar image file</returns>
    /// <response code="200">Returns the avatar image</response>
    /// <response code="400">If the image could not be read from storage (file_storage_download_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    /// <response code="404">If the ID belongs to another account or the user has no avatar (avatar_not_found), or the image is missing from storage (file_storage_not_found)</response>
    [RequestScope(RequestScopeKind.Account)]
    [HttpGet("{userId:guid}/avatar")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType(typeof(Stream), StatusCodes.Status200OK, "image/webp")]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult> GetAvatar(Guid userId, CancellationToken cancellationToken)
    {
        var result = await userService.GetAvatarAsync(userId, cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return File(result.Value.Data, result.Value.ContentType);
    }

    /// <summary>
    /// Permanently deletes the current authenticated user's account.
    /// </summary>
    /// <remarks>
    /// Requires password confirmation. Revokes all tokens and clears auth cookies. A workspace owner
    /// must transfer ownership first. Other workspace memberships are removed with the account.
    /// </remarks>
    /// <param name="request">The account deletion request containing the user's password</param>
    /// <response code="204">Account successfully deleted</response>
    /// <response code="400">If validation fails (validation_failed), the account no longer exists (user_not_found), the password is wrong (user_delete_invalid_password), deleting the account would leave no platform operator (user_last_superuser_cannot_delete), the account owns a workspace and must transfer ownership first (user_workspace_owner_cannot_delete), or the deletion failed (user_delete_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated, or user_not_authenticated when the session carries no user ID)</response>
    /// <response code="409">Another account change is in progress. Try again (user_delete_busy).</response>
    [RequestScope(RequestScopeKind.Account)]
    [HttpDelete("me")]
    [EnableRateLimiting(RateLimitPolicies.Sensitive)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult> DeleteAccount(
        [FromBody] DeleteAccountRequest request,
        CancellationToken cancellationToken)
    {
        var result = await userService.DeleteAccountAsync(request.ToInput(), cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return NoContent();
    }

    /// <summary>
    /// Gets how many active sessions the current user has.
    /// </summary>
    /// <remarks>
    /// Counts sign-ins that could still be refreshed now, the calling one included. Signing out, a password change or
    /// an admin lock ends every session. A browser that only cleared its cookies counts until its session expires.
    /// </remarks>
    /// <returns>The number of active sessions</returns>
    /// <response code="200">Returns the number of active sessions</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated, or user_not_authenticated when the session carries no user ID)</response>
    [RequestScope(RequestScopeKind.Account)]
    [HttpGet("me/sessions")]
    [ProducesResponseType(typeof(UserSessionsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<UserSessionsResponse>> GetMySessions(CancellationToken cancellationToken)
    {
        var result = await userService.GetActiveSessionCountAsync(cancellationToken);

        if (!result.IsSuccess)
        {
            return ProblemFactory.Create(result.Error, result.ErrorType);
        }

        return Ok(new UserSessionsResponse { ActiveCount = result.Value });
    }

    /// <summary>
    /// Gets the current authenticated user's audit activity log.
    /// </summary>
    /// <param name="request">Pagination parameters</param>
    /// <returns>A paginated list of the current user's audit events</returns>
    /// <response code="200">Returns the audit events</response>
    /// <response code="400">If validation fails (validation_failed)</response>
    /// <response code="401">If the user is not authenticated (auth_not_authenticated)</response>
    [RequestScope(RequestScopeKind.Account)]
    [HttpGet("me/audit")]
    [ProducesResponseType(typeof(ListAuditEventsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    public async Task<ActionResult<ListAuditEventsResponse>> GetMyAuditLog(
        [FromQuery] ListAuditEventsRequest request,
        CancellationToken cancellationToken)
    {
        var userId = userContext.AuthenticatedUserId;
        var result = await auditService.GetUserAuditEventsAsync(userId, request.PageNumber, request.PageSize, cancellationToken);
        return Ok(result.ToResponse());
    }
}
