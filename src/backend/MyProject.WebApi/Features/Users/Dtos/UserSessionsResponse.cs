using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Users.Dtos;

/// <summary>
/// The current user's sessions.
/// </summary>
public class UserSessionsResponse
{
    /// <summary>
    /// How many sign-ins could still be refreshed now, the calling one included. Each sign-in counts once,
    /// however often it was refreshed.
    /// </summary>
    public int ActiveCount { [UsedImplicitly] get; [UsedImplicitly] init; }
}
