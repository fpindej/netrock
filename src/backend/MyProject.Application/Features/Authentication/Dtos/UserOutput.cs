namespace MyProject.Application.Features.Authentication.Dtos;

/// <summary>
/// Output representing a user's profile information.
/// </summary>
/// <param name="Id">The user's unique identifier.</param>
/// <param name="UserName">The user's username (same as email in this system).</param>
/// <param name="FirstName">The user's first name, or <c>null</c> if not set.</param>
/// <param name="LastName">The user's last name, or <c>null</c> if not set.</param>
/// <param name="PhoneNumber">The user's phone number, or <c>null</c> if not set.</param>
/// <param name="Bio">The user's biography text, or <c>null</c> if not set.</param>
/// <param name="HasAvatar">Whether the user has an uploaded avatar image.</param>
/// <param name="Roles">The user's platform-scope roles. Tenant-scope roles and workspace roles are never included.</param>
/// <param name="Permissions">The platform-scope permissions the user's platform roles grant, by name. Never the wildcard, a tenant-scope permission or a workspace grant.</param>
/// <param name="IsEmailConfirmed">Whether the user's email address has been confirmed.</param>
/// <param name="IsTwoFactorEnabled">Whether the user has two-factor authentication enabled.</param>
/// <param name="LinkedProviders">External OAuth2 providers linked to this account.</param>
/// <param name="HasPassword">Whether the user has a password set (false for OAuth-only accounts).</param>
public record UserOutput(
    Guid Id,
    string UserName,
    string? FirstName,
    string? LastName,
    string? PhoneNumber,
    string? Bio,
    bool HasAvatar,
    IEnumerable<string> Roles,
    IReadOnlyList<string> Permissions,
    bool IsEmailConfirmed = false,
    bool IsTwoFactorEnabled = false,
    IReadOnlyList<string>? LinkedProviders = null,
    bool HasPassword = true
)
{
    /// <summary>
    /// Email is derived from UserName (they are the same value in this system).
    /// </summary>
    public string Email => UserName;
}
