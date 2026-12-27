using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Shared;

namespace MyProject.Application.Features.Authentication;

/// <summary>
/// Provides external OAuth2 authentication operations including challenge initiation,
/// callback handling, provider discovery, and account linking/unlinking.
/// </summary>
public interface IExternalAuthService
{
    /// <summary>
    /// Creates an OAuth2 authorization challenge by generating a state token and building the provider's auth URL.
    /// When the caller is authenticated, the state is a link request for that user; otherwise it is a sign-in.
    /// </summary>
    /// <remarks>
    /// Cookie clients must pass <paramref name="useCookies"/> as <c>true</c> here and to <see cref="HandleCallbackAsync"/>.
    /// Clients that do not use cookies must verify themselves that the state returned by the provider
    /// is the one they started.
    /// </remarks>
    /// <param name="input">The challenge input containing provider name and redirect URI.</param>
    /// <param name="useCookies">Whether to bind the state to the calling browser with an HttpOnly cookie.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A result containing the authorization URL on success.</returns>
    Task<Result<ExternalChallengeOutput>> CreateChallengeAsync(ExternalChallengeInput input, bool useCookies, CancellationToken cancellationToken);

    /// <summary>
    /// Handles the OAuth2 callback by validating state, exchanging the code, and performing account linking/creation.
    /// A state created by an authenticated user links the provider to that user's account.
    /// A state created anonymously either logs in, auto-links by email, or creates a new account.
    /// </summary>
    /// <remarks>
    /// The caller must be exactly who created the state: a link request can only be completed while authenticated
    /// as the user who started it, and a sign-in only while unauthenticated. The state cookie does not replace
    /// authentication, so cookie clients should refresh an expired session before the callback.
    /// An anonymous state never auto-links by email to an account with two-factor authentication enabled or holding
    /// a platform-scope role; that owner links the provider while signed in. A login that is already linked keeps
    /// signing in by its provider key.
    /// </remarks>
    /// <param name="input">The callback input containing the authorization code and state token.</param>
    /// <param name="useCookies">Whether to require the state cookie set by the challenge and set authentication cookies.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A result containing tokens and operation metadata on success.</returns>
    Task<Result<ExternalCallbackOutput>> HandleCallbackAsync(ExternalCallbackInput input, bool useCookies, CancellationToken cancellationToken);

    /// <summary>
    /// Unlinks an external provider from the current authenticated user's account.
    /// Fails if this is the user's last authentication method (no password and only one linked provider).
    /// </summary>
    /// <param name="provider">The provider name to unlink.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A result indicating success or failure.</returns>
    Task<Result> UnlinkProviderAsync(string provider, CancellationToken cancellationToken);

    /// <summary>
    /// Returns all configured and enabled external authentication providers.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A list of available provider information.</returns>
    Task<IReadOnlyList<ExternalProviderInfo>> GetAvailableProvidersAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Gets the names of external providers linked to a specific user.
    /// </summary>
    /// <param name="userId">The user ID to query.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A list of linked provider names.</returns>
    Task<IReadOnlyList<string>> GetLinkedProvidersAsync(Guid userId, CancellationToken cancellationToken);

    /// <summary>
    /// Sets an initial password for a passwordless OAuth-created account.
    /// </summary>
    /// <param name="input">The input containing the new password.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A result indicating success or failure.</returns>
    Task<Result> SetPasswordAsync(SetPasswordInput input, CancellationToken cancellationToken);
}
