namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// An explicit order for the admin users list. Serialized by name.
/// </summary>
public enum AdminUserSort
{
    /// <summary>Newest account first. Accounts with an unknown creation time come last.</summary>
    Newest
}
