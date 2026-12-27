namespace MyProject.Application.Identity;

/// <summary>
/// Provides access to the current authenticated user's identity claims.
/// </summary>
public interface IUserContext
{
    /// <summary>
    /// Gets the current user's unique identifier, or <c>null</c> if not authenticated.
    /// </summary>
    Guid? UserId { get; }

    /// <summary>
    /// Gets the current user's email address, or <c>null</c> if not authenticated.
    /// </summary>
    string? Email { get; }

    /// <summary>
    /// Gets the current user's username, or <c>null</c> if not authenticated.
    /// </summary>
    string? UserName { get; }

    /// <summary>
    /// Gets the current user's unique identifier.
    /// Throws <see cref="InvalidOperationException"/> if the request is not authenticated.
    /// Use this on endpoints that are guaranteed to be authenticated (e.g. behind <c>[Authorize]</c>
    /// or <c>[RequirePermission]</c>).
    /// </summary>
    Guid AuthenticatedUserId { get; }

    /// <summary>
    /// Gets a value indicating whether the current request is authenticated.
    /// </summary>
    bool IsAuthenticated { get; }

    /// <summary>
    /// Determines whether the current user has the specified permission, decided by
    /// <see cref="PermissionEvaluator.HasPermission"/> from the permission claims authentication restored from the
    /// database for this request's scope. Account and public requests carry none.
    /// A platform operator role grants every permission through the wildcard claim.
    /// Always <c>false</c> in a workspace request: global permissions never authorize workspace work.
    /// </summary>
    /// <param name="permission">The permission claim value to check.</param>
    /// <returns><c>true</c> if the user holds the permission, directly or through the wildcard; otherwise <c>false</c>.</returns>
    bool HasPermission(string permission);
}
