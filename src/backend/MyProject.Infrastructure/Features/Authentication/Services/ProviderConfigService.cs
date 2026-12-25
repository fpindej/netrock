using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using MyProject.Application.Caching.Constants;
using MyProject.Application.Cryptography;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Authentication;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Services.ExternalProviders;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;
using Npgsql;

namespace MyProject.Infrastructure.Features.Authentication.Services;

/// <summary>
/// Manages OAuth provider configuration with DB storage as the single source of truth.
/// Uses <see cref="HybridCache"/> with 5-minute TTL per provider.
/// </summary>
internal sealed class ProviderConfigService(
    MyProjectDbContext dbContext,
    ISecretEncryptionService encryptionService,
    IEnumerable<IExternalAuthProvider> providers,
    HybridCache hybridCache,
    IAuditService auditService,
    TimeProvider timeProvider,
    ILogger<ProviderConfigService> logger) : IProviderConfigService
{
    private static readonly HybridCacheEntryOptions CacheOptions = new()
    {
        Expiration = TimeSpan.FromMinutes(5)
    };

    private const string UnconfiguredVersion = "unconfigured";

    private const int MaxWriteAttempts = 5;

    /// <inheritdoc />
    public async Task<IReadOnlyList<ProviderConfigOutput>> GetAllAsync(CancellationToken cancellationToken)
    {
        var dbConfigs = await dbContext.Set<ExternalProviderConfig>()
            .AsNoTracking()
            .ToDictionaryAsync(c => c.Provider, StringComparer.OrdinalIgnoreCase, cancellationToken);

        var result = new List<ProviderConfigOutput>();

        foreach (var provider in providers)
        {
            if (dbConfigs.TryGetValue(provider.Name, out var dbConfig))
            {
                string? clientId;
                try
                {
                    clientId = encryptionService.Decrypt(dbConfig.EncryptedClientId);
                }
                catch (CryptographicException ex)
                {
                    logger.LogError(ex, "Failed to decrypt client ID for provider {Provider}", provider.Name);
                    clientId = null;
                }

                result.Add(new ProviderConfigOutput(
                    provider.Name,
                    provider.DisplayName,
                    dbConfig.IsEnabled,
                    clientId,
                    HasClientSecret: !string.IsNullOrEmpty(dbConfig.EncryptedClientSecret),
                    Source: "database",
                    dbConfig.UpdatedAt,
                    dbConfig.UpdatedBy,
                    VersionOf(dbConfig)));
            }
            else
            {
                result.Add(new ProviderConfigOutput(
                    provider.Name,
                    provider.DisplayName,
                    IsEnabled: false,
                    ClientId: null,
                    HasClientSecret: false,
                    Source: "unconfigured",
                    UpdatedAt: null,
                    UpdatedBy: null,
                    VersionOf(null)));
            }
        }

        return result;
    }

    /// <inheritdoc />
    public async Task<Result<int>> GetDependentUserCountAsync(string provider, CancellationToken cancellationToken)
    {
        var knownProvider = providers.FirstOrDefault(
            p => string.Equals(p.Name, provider, StringComparison.OrdinalIgnoreCase));

        if (knownProvider is null)
        {
            return Result<int>.Failure(ErrorMessages.ExternalAuth.UnknownProvider, ErrorType.Validation);
        }

        var canonicalName = knownProvider.Name;

        var count = await dbContext.Users.CountAsync(
            u => u.PasswordHash == null
                 && dbContext.UserLogins.Any(l => l.UserId == u.Id && l.LoginProvider == canonicalName)
                 && !dbContext.UserLogins.Any(l => l.UserId == u.Id && l.LoginProvider != canonicalName),
            cancellationToken);

        return Result<int>.Success(count);
    }

    /// <inheritdoc />
    public async Task<ProviderCredentialsOutput?> GetCredentialsAsync(
        string provider, CancellationToken cancellationToken)
    {
        var cached = await hybridCache.GetOrCreateAsync(
            CacheKeys.ProviderConfig(provider),
            async ct => await LoadCredentialsAsync(provider, ct),
            CacheOptions,
            cancellationToken: cancellationToken);

        return cached;
    }

    /// <inheritdoc />
    public async Task<Result> UpsertAsync(
        Guid callerUserId, UpsertProviderConfigInput input, CancellationToken cancellationToken)
    {
        var knownProvider = providers.FirstOrDefault(
            p => string.Equals(p.Name, input.Provider, StringComparison.OrdinalIgnoreCase));

        if (knownProvider is null)
        {
            return Result.Failure(ErrorMessages.ExternalAuth.UnknownProvider, ErrorType.Validation);
        }

        var canonicalName = knownProvider.Name;

        if (!await TryWriteAsync(callerUserId, canonicalName, input, cancellationToken))
        {
            return Result.Failure(ErrorMessages.ExternalAuth.ProviderConfigConflict, ErrorType.Validation);
        }

        // The change is committed: audit it first (LogAsync never throws) and without the request token. An event
        // whose save is cancelled stays pending for a later save this operation never makes, so a client disconnect
        // (or a cancelled cache eviction) would otherwise leave a credential change unaudited.
        await auditService.LogAsync(
            AuditActions.AdminUpdateOAuthProvider,
            userId: callerUserId,
            metadata: JsonSerializer.Serialize(new
            {
                provider = canonicalName,
                enabled = input.IsEnabled,
                authorityScope = AuditAuthorityScopes.Platform
            }));

        await hybridCache.RemoveAsync(CacheKeys.ProviderConfig(canonicalName), cancellationToken);

        return Result.Success();
    }

    /// <summary>
    /// Writes the configuration if the stored one still has the expected version. A write without an expected version
    /// is applied again on top of a concurrent change, so the last write wins.
    /// </summary>
    /// <returns><c>false</c> when the write conflicts with a concurrent change and nothing was stored.</returns>
    private async Task<bool> TryWriteAsync(
        Guid callerUserId, string canonicalName, UpsertProviderConfigInput input, CancellationToken cancellationToken)
    {
        for (var attempt = 1; attempt <= MaxWriteAttempts; attempt++)
        {
            var config = await dbContext.Set<ExternalProviderConfig>()
                .FirstOrDefaultAsync(c => c.Provider == canonicalName, cancellationToken);

            if (input.ExpectedVersion is not null && input.ExpectedVersion != VersionOf(config))
            {
                return false;
            }

            var utcNow = timeProvider.GetUtcNow().UtcDateTime;

            if (config is not null)
            {
                config.UpdatedAt = utcNow;
                config.UpdatedBy = callerUserId;
            }
            else
            {
                config = new ExternalProviderConfig
                {
                    Id = Guid.NewGuid(),
                    Provider = canonicalName,
                    CreatedAt = utcNow
                };
                dbContext.Set<ExternalProviderConfig>().Add(config);
            }

            config.IsEnabled = input.IsEnabled;
            config.EncryptedClientId = encryptionService.Encrypt(input.ClientId);

            if (input.ClientSecret is not null)
            {
                config.EncryptedClientSecret = encryptionService.Encrypt(input.ClientSecret);
            }

            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateException ex) when (IsWriteConflict(ex))
            {
                dbContext.Entry(config).State = EntityState.Detached;

                // The execution strategy replays a write whose commit was not acknowledged, and the replay conflicts
                // with the committed row. Every encryption uses a new nonce, so the ciphertext identifies this write.
                var alreadyWritten = await dbContext.Set<ExternalProviderConfig>().AnyAsync(
                    c => c.Provider == canonicalName && c.EncryptedClientId == config.EncryptedClientId,
                    cancellationToken);

                if (alreadyWritten)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsWriteConflict(DbUpdateException exception) =>
        exception is DbUpdateConcurrencyException
        || exception.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    private static string VersionOf(ExternalProviderConfig? config) =>
        config?.Version.ToString(CultureInfo.InvariantCulture) ?? UnconfiguredVersion;

    /// <inheritdoc />
    public async Task<Result> TestConnectionAsync(
        Guid callerUserId, string provider, CancellationToken cancellationToken)
    {
        var knownProvider = providers.FirstOrDefault(
            p => string.Equals(p.Name, provider, StringComparison.OrdinalIgnoreCase));

        if (knownProvider is null)
        {
            return Result.Failure(ErrorMessages.ExternalAuth.UnknownProvider, ErrorType.Validation);
        }

        var canonicalName = knownProvider.Name;

        var dbConfig = await dbContext.Set<ExternalProviderConfig>()
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Provider == canonicalName, cancellationToken);

        if (dbConfig is null || string.IsNullOrEmpty(dbConfig.EncryptedClientId)
                             || string.IsNullOrEmpty(dbConfig.EncryptedClientSecret))
        {
            return Result.Failure(ErrorMessages.ExternalAuth.TestConnectionNotConfigured, ErrorType.Validation);
        }

        var credentials = new ProviderCredentials(
            encryptionService.Decrypt(dbConfig.EncryptedClientId),
            encryptionService.Decrypt(dbConfig.EncryptedClientSecret));

        // The probe runs with the decrypted credentials, so it is recorded whether it returns or throws. A probe that
        // throws (for example on a token endpoint response that is not JSON) may already have sent the credentials,
        // so it is recorded as failed before the exception propagates.
        Result result;
        try
        {
            result = await knownProvider.TestConnectionAsync(credentials, cancellationToken);
        }
        catch
        {
            await LogTestConnectionAuditAsync(callerUserId, canonicalName, success: false);
            throw;
        }

        await LogTestConnectionAuditAsync(callerUserId, canonicalName, result.IsSuccess);
        return result;
    }

    /// <summary>
    /// Records the platform audit event of a provider connection test, with the caller as the actor. The write takes
    /// no request token: an audit event whose save is cancelled stays pending for a later save this operation never
    /// makes, so a client disconnect would otherwise leave a probe that used the stored credentials unaudited.
    /// </summary>
    private Task LogTestConnectionAuditAsync(Guid callerUserId, string provider, bool success) =>
        auditService.LogAsync(
            AuditActions.AdminTestOAuthProvider,
            userId: callerUserId,
            metadata: JsonSerializer.Serialize(new
            {
                provider,
                success,
                authorityScope = AuditAuthorityScopes.Platform
            }));

    private async Task<ProviderCredentialsOutput?> LoadCredentialsAsync(
        string provider, CancellationToken cancellationToken)
    {
        var dbConfig = await dbContext.Set<ExternalProviderConfig>()
            .AsNoTracking()
            .FirstOrDefaultAsync(c => c.Provider == provider, cancellationToken);

        if (dbConfig is null || !dbConfig.IsEnabled)
        {
            return null;
        }

        var clientSecret = string.IsNullOrEmpty(dbConfig.EncryptedClientSecret)
            ? string.Empty
            : encryptionService.Decrypt(dbConfig.EncryptedClientSecret);

        return new ProviderCredentialsOutput(
            encryptionService.Decrypt(dbConfig.EncryptedClientId),
            clientSecret);
    }
}
