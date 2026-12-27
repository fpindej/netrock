using System.ComponentModel;
using JetBrains.Annotations;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Admin.Dtos.ListUsers;

/// <summary>
/// Request parameters for listing users with optional filtering and ordering.
/// </summary>
public class ListUsersRequest : PaginatedRequest
{
    /// <summary>
    /// Optional search term to filter users by first or last name. It also matches the email only
    /// when the caller has the platform.users.view_pii permission.
    /// </summary>
    [Description("Optional search term to filter users by first or last name. It also matches the email only when the caller has the platform.users.view_pii permission.")]
    public string? Search { get; [UsedImplicitly] set; }

    /// <summary>
    /// Newest lists the newest accounts first, with accounts of unknown creation time last. Without it,
    /// users are ordered by email, or by name when the caller lacks the platform.users.view_pii permission.
    /// </summary>
    [Description("Newest lists the newest accounts first, with accounts of unknown creation time last. Without it, users are ordered by email, or by name when the caller lacks the platform.users.view_pii permission.")]
    public AdminUserSort? Sort { get; [UsedImplicitly] set; }

    /// <summary>
    /// When true, only users an administrator invited who have not set a password or linked an external
    /// login yet, even if the invitation link expired. totalCount is then the
    /// number of pending invitations.
    /// </summary>
    [Description("When true, only users an administrator invited who have not set a password or linked an external login yet, even if the invitation link expired. totalCount is then the number of pending invitations.")]
    public bool PendingInvitationsOnly { get; [UsedImplicitly] set; }
}
