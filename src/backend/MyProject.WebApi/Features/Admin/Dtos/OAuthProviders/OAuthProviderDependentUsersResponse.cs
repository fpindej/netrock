using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Admin.Dtos.OAuthProviders;

/// <summary>
/// Represents how many users depend on an OAuth provider to sign in.
/// </summary>
public class OAuthProviderDependentUsersResponse
{
    /// <summary>
    /// The number of users whose only sign-in method is the provider.
    /// </summary>
    public int Count { [UsedImplicitly] get; [UsedImplicitly] init; }
}
