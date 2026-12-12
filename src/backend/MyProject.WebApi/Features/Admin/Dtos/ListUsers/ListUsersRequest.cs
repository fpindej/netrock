using System.ComponentModel;
using JetBrains.Annotations;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Admin.Dtos.ListUsers;

/// <summary>
/// Request parameters for listing users with optional search filtering.
/// </summary>
public class ListUsersRequest : PaginatedRequest
{
    /// <summary>
    /// Optional search term to filter users by first or last name. It also matches the email only
    /// when the caller has the users.view_pii permission.
    /// </summary>
    [Description("Optional search term to filter users by first or last name. It also matches the email only when the caller has the users.view_pii permission.")]
    public string? Search { get; [UsedImplicitly] set; }
}
