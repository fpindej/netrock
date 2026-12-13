namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// Where a role is placed relative to another role (the anchor). Serialized by name. Roles that share
/// a rank form one level; levels are ordered by rank, highest first.
/// </summary>
public enum RolePlacement
{
    /// <summary>A new level directly above the anchor's level, below the next higher level.</summary>
    Above,

    /// <summary>The anchor's level: the role gets the anchor's rank, so neither outranks the other.</summary>
    SameAs,

    /// <summary>A new level directly below the anchor's level, above the next lower level.</summary>
    Below,

    /// <summary>The rank-0 level, which outranks no one. Takes no anchor.</summary>
    NoAuthority
}
