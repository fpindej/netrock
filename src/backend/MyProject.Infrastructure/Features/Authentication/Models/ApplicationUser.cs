using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Identity;

namespace MyProject.Infrastructure.Features.Authentication.Models;

/// <summary>
/// Extended Identity user with additional profile fields.
/// </summary>
// ReSharper disable once ClassNeverInstantiated.Global
public class ApplicationUser : IdentityUser<Guid>
{
    /// <summary>
    /// Gets or sets the user's first name.
    /// </summary>
    [MaxLength(255)]
    public string? FirstName { get; set; }

    /// <summary>
    /// Gets or sets the user's last name.
    /// </summary>
    [MaxLength(255)]
    public string? LastName { get; set; }

    /// <summary>
    /// Gets or sets the user's biography text.
    /// </summary>
    [MaxLength(1000)]
    public string? Bio { get; set; }

    /// <summary>
    /// Gets or sets whether the user has an uploaded avatar image stored in file storage.
    /// </summary>
    public bool HasAvatar { get; set; }

    /// <summary>
    /// Gets or sets the UTC timestamp when the account was created, or <c>null</c> when it is unknown because the
    /// account existed before creation times were recorded. Set by <c>AuditingInterceptor</c> on insert.
    /// </summary>
    public DateTime? CreatedAt { get; set; }

    /// <summary>
    /// Gets or sets the UTC timestamp when an administrator invited the user, or <c>null</c> when no invitation is
    /// waiting: the account was not created by an administrator, or the invitation was accepted. An invited account
    /// has a random password nobody knows, so its password hash cannot tell the two apart. Cleared in the same save
    /// as the first password the user sets or the first external login linked to the account, and never set again.
    /// </summary>
    public DateTime? InvitedAt { get; set; }
}
