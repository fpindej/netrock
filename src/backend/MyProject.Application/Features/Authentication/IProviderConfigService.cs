using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Shared;

namespace MyProject.Application.Features.Authentication;

/// <summary>
/// Manages OAuth provider configuration with DB storage as the single source of truth.
/// </summary>
public interface IProviderConfigService
{
    /// <summary>
    /// Returns configuration state for all known providers.
    /// </summary>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A list of provider configurations.</returns>
    Task<IReadOnlyList<ProviderConfigOutput>> GetAllAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Counts the users whose only sign-in method is the given provider: a login for it, no password and no login
    /// for any other provider. The count is read from the database on every call.
    /// </summary>
    /// <param name="provider">The provider name (e.g. "Google").</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The number of dependent users, or a failure when the provider is unknown.</returns>
    Task<Result<int>> GetDependentUserCountAsync(string provider, CancellationToken cancellationToken);

    /// <summary>
    /// Returns decrypted credentials for the given provider, or null if not configured or disabled.
    /// </summary>
    /// <param name="provider">The provider name (e.g. "Google").</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>The provider info and credentials, or null.</returns>
    Task<ProviderCredentialsOutput?> GetCredentialsAsync(string provider, CancellationToken cancellationToken);

    /// <summary>
    /// Creates or updates a provider's configuration in the database.
    /// Validates that the provider name is known, encrypts secrets before storing,
    /// invalidates cache, and logs an audit event. When the input carries an expected version, the write fails
    /// with a conflict if the stored configuration was created or changed since that version was read.
    /// </summary>
    /// <param name="callerUserId">The ID of the admin performing the update.</param>
    /// <param name="input">The provider configuration input.</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A result indicating success or failure.</returns>
    Task<Result> UpsertAsync(Guid callerUserId, UpsertProviderConfigInput input, CancellationToken cancellationToken);

    /// <summary>
    /// Tests whether the stored credentials for a provider are valid by probing the provider's token endpoint.
    /// Works even for disabled providers (tests credentials, not enabled state).
    /// </summary>
    /// <param name="callerUserId">The ID of the admin performing the test.</param>
    /// <param name="provider">The provider name (e.g. "Google").</param>
    /// <param name="cancellationToken">A cancellation token.</param>
    /// <returns>A result indicating whether the credentials are valid.</returns>
    Task<Result> TestConnectionAsync(Guid callerUserId, string provider, CancellationToken cancellationToken);
}
