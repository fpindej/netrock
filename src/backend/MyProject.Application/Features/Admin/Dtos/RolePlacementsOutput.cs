namespace MyProject.Application.Features.Admin.Dtos;

/// <summary>
/// The places a role could be moved to, top to bottom.
/// </summary>
/// <param name="RoleId">The role the places are for.</param>
/// <param name="CurrentRank">The role's current rank.</param>
/// <param name="Options">The places, highest first; empty for a platform-scope role.</param>
public record RolePlacementsOutput(
    Guid RoleId,
    int CurrentRank,
    IReadOnlyList<RolePlacementOptionOutput> Options);
