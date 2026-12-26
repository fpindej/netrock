using System.Security.Cryptography;
using System.Text.Json;
using MyProject.Application.Cryptography;
using MyProject.Application.Identity;
using MyProject.Application.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>
/// Stores the runtime assistant switch in the database. Every read goes to the database (no cache),
/// so a change takes effect on the next request on every API instance.
/// </summary>
internal sealed class AssistantSettingsService(
    MyProjectDbContext dbContext,
    IOptions<AssistantOptions> options,
    IAuditService auditService,
    TimeProvider timeProvider,
    AssistantConnection connection,
    [FromKeyedServices(AssistantOptions.SectionName)] ISecretEncryptionService encryption,
    IMemoryCache cache,
    IUserContext user,
    ITenantContext tenant,
    ILogger<AssistantSettingsService> logger) : IAssistantSettingsService
{
    private const int MaxWriteAttempts = 3;

    /// <inheritdoc />
    public async Task<AssistantSettingsOutput> GetAsync(CancellationToken cancellationToken)
    {
        var setting = await TryReadAsync(cancellationToken);
        var isEnabled = setting?.IsEnabled ?? false;
        var settings = Resolve(setting);
        var catalog = options.Value.Catalog();
        var today = Today;
        var used = setting is null ? 0 : await dbContext.Set<AssistantUsage>().AsNoTracking()
            .Where(x => x.Id == Guid.Empty && x.Day == today).Select(x => x.Requests)
            .SingleOrDefaultAsync(cancellationToken);

        return new AssistantSettingsOutput(
            isEnabled,
            AssistantAvailabilityRules.Resolve(settings, isEnabled),
            settings.IsConfigured ? settings.Model : null,
            setting?.UpdatedAt)
        {
            Configuration = new AssistantConfigurationOutput(
                catalog.ToDictionary(x => x.Key, x => x.Value.Models),
                setting?.Provider ?? (catalog.ContainsKey(AssistantOptions.DefaultProvider) ? AssistantOptions.DefaultProvider : string.Empty),
                setting?.Model ?? options.Value.Model,
                !string.IsNullOrEmpty(settings.ApiKey),
                setting?.Destination is not null && (setting.Provider ?? AssistantOptions.DefaultProvider) == AssistantOptions.DefaultProvider
                    && options.Value.IsConfigured,
                setting?.UserLimit ?? 20, setting?.DeploymentLimit ?? 500,
                used, settings.Timeout.TotalSeconds, setting?.Revision ?? Guid.Empty)
        };
    }

    /// <inheritdoc />
    public async Task<AssistantStatusOutput> GetStatusAsync(CancellationToken ct)
    {
        var row = options.Value.Enabled ? await TryReadAsync(ct) : null;
        if (row is not { IsEnabled: true })
        {
            return new AssistantStatusOutput(false, null);
        }

        // Always read the switch. Cache only credential validity, never a decrypted key or the switch.
        var provider = row.Provider ?? AssistantOptions.DefaultProvider;
        var model = row.Model ?? options.Value.Model;
        var valid = cache.GetOrCreate((typeof(AssistantSetting), row.ConnectionRevision, provider, model, row.Destination, row.EncryptedKey),
            entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1);
                return Resolve(row).IsConfigured;
            });
        return valid ? new AssistantStatusOutput(true, model) { Provider = provider } : new AssistantStatusOutput(false, null);
    }

    private sealed class Credential
    {
        public required string Provider { get; init; }
        public required string Destination { get; init; }
        public required string Key { get; init; }
    }

    private DateOnly Today => DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);

    private AssistantOptions Resolve(AssistantSetting? row)
    {
        var defaults = options.Value;
        var provider = row?.Provider ?? AssistantOptions.DefaultProvider;
        var model = row?.Model ?? defaults.Model;
        if (!defaults.Catalog().TryGetValue(provider, out var destination) || !destination.Models.Contains(model))
        {
            return new AssistantOptions { Enabled = defaults.Enabled };
        }

        var key = string.Empty;
        if (row?.Destination is null && provider == AssistantOptions.DefaultProvider)
        {
            key = defaults.ApiKey;
        }
        else if (row?.Destination == destination.BaseUrl && row.EncryptedKey is { } encrypted)
        {
            try
            {
                // Authenticate the provider and URL inside the encrypted value too. A copied
                // ciphertext (including one from another feature) cannot be used as a key.
                var credential = JsonSerializer.Deserialize<Credential>(encryption.Decrypt(encrypted));
                if (credential?.Provider == provider && credential.Destination == destination.BaseUrl)
                {
                    key = credential.Key;
                }
            }
            catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException or JsonException)
            {
                logger.LogWarning("Assistant credential unreadable, connection disabled");
            }
        }

        return new AssistantOptions
        {
            Enabled = defaults.Enabled,
            Model = model,
            BaseUrl = destination.BaseUrl,
            ApiKey = key,
            Timeout = defaults.Timeout,
            Effort = defaults.Effort,
            MaxOutputTokens = defaults.MaxOutputTokens
        };
    }

    /// <inheritdoc />
    public async Task<bool> IsTurnedOnAsync(CancellationToken cancellationToken)
    {
        var row = await TryReadAsync(cancellationToken);
        return row is { IsEnabled: true } && (connection.Revision is null || row.ConnectionRevision == connection.Revision);
    }

    /// <inheritdoc />
    public async Task<Result> ConfigureAsync(Guid actor, AssistantConfigurationInput input, CancellationToken ct)
    {
        var row = await dbContext.Set<AssistantSetting>().SingleOrDefaultAsync(x => x.Id == AssistantSetting.SingletonId, ct);
        var setting = row ?? new AssistantSetting { Id = AssistantSetting.SingletonId };
        var userLimit = input.UserLimit ?? setting.UserLimit;
        var deploymentLimit = input.DeploymentLimit ?? setting.DeploymentLimit;
        var catalog = options.Value.Catalog();
        var provider = input.Provider ?? setting.Provider ?? AssistantOptions.DefaultProvider;
        var model = input.Model ?? setting.Model ?? options.Value.Model;
        catalog.TryGetValue(provider, out var target);
        var selecting = input.Provider is not null || input.Model is not null;
        if (setting.Revision != input.Revision)
        {
            return ConfigurationConflict();
        }

        if (userLimit > deploymentLimit
            || (input.UseEnvironmentKey && (provider != AssistantOptions.DefaultProvider || !options.Value.IsConfigured))
            || ((selecting || input.ApiKey is not null) && target?.Models.Contains(model) != true))
        {
            return Result.Failure(ErrorMessages.Assistant.InvalidConfiguration, ErrorType.Validation);
        }

        // Credentials never move between providers, even when both share a gateway.
        var changedProvider = provider != (setting.Provider ?? AssistantOptions.DefaultProvider);
        if (input.UseEnvironmentKey)
        {
            setting.Destination = null;
            setting.EncryptedKey = null;
        }
        else if (input.Revoke || input.ApiKey is not null || changedProvider)
        {
            setting.Destination = target?.BaseUrl ?? string.Empty;
            setting.EncryptedKey = input.ApiKey is null ? null : encryption.Encrypt(JsonSerializer.Serialize(
                new Credential { Provider = provider, Destination = setting.Destination, Key = input.ApiKey }));
        }
        if (selecting)
        {
            setting.Provider = provider;
            setting.Model = model;
        }
        if (selecting || input.UseEnvironmentKey || input.Revoke || input.ApiKey is not null)
        {
            setting.ConnectionRevision = Guid.NewGuid();
        }
        setting.UserLimit = userLimit;
        setting.DeploymentLimit = deploymentLimit;
        setting.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;
        setting.UpdatedBy = actor;
        setting.Revision = Guid.NewGuid();
        if (row is null)
        {
            dbContext.Add(setting);
        }

        try
        {
            await dbContext.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (IsConflict(ex))
        {
            logger.LogInformation("Concurrent assistant configuration update rejected");
            dbContext.Entry(setting).State = EntityState.Detached;
            return ConfigurationConflict();
        }

        await auditService.LogAsync(AuditActions.AdminConfigureAssistant, userId: actor,
            metadata: JsonSerializer.Serialize(new
            {
                provider,
                model,
                userLimit,
                deploymentLimit,
                credential = input.UseEnvironmentKey ? "environment" : input.ApiKey is not null ? "rotated" : input.Revoke || changedProvider ? "revoked" : "unchanged",
                authorityScope = AuditAuthorityScopes.Platform
            }), ct: CancellationToken.None);
        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result> ReserveAsync(CancellationToken ct)
    {
        connection.Settings = null;
        if (tenant.Current.Kind != TenantScopeKind.SingleTenant || user.UserId is not Guid id || id == Guid.Empty)
        {
            return Unavailable();
        }

        for (var attempt = 0; attempt < MaxWriteAttempts; attempt++)
        {
            var setting = await TryReadAsync(ct);
            var settings = Resolve(setting);
            if (setting is not { IsEnabled: true } || !settings.Enabled || !settings.IsConfigured)
            {
                return Unavailable();
            }

            var day = Today;
            var rows = await dbContext.Set<AssistantUsage>().Where(x => x.Id == id || x.Id == Guid.Empty)
                .ToListAsync(ct);
            var total = Counter(rows, Guid.Empty, day);
            var personal = Counter(rows, id, day);
            if (total.Requests >= setting.DeploymentLimit || personal.Requests >= setting.UserLimit)
            {
                return Result.Failure(ErrorMessages.Assistant.QuotaExceeded, ErrorType.Validation);
            }

            // One transactional save. A competing insert or version change forces a fresh read of both.
            foreach (var counter in new[] { total, personal })
            {
                counter.Requests++;
                counter.Revision = Guid.NewGuid();
                if (dbContext.Entry(counter).State == EntityState.Detached)
                {
                    dbContext.Add(counter);
                }
            }

            try
            {
                await dbContext.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (IsConflict(ex))
            {
                dbContext.Entry(total).State = EntityState.Detached;
                dbContext.Entry(personal).State = EntityState.Detached;
                continue;
            }

            connection.Provider = setting.Provider ?? AssistantOptions.DefaultProvider;
            connection.Revision = setting.ConnectionRevision;
            // Bound audit volume to first use, halfway and exhaustion per stable daily limit.
            if (total.Requests == 1 || total.Requests == setting.DeploymentLimit / 2 || total.Requests == setting.DeploymentLimit)
            {
                await auditService.LogAsync(AuditActions.AssistantUsage,
                    metadata: JsonSerializer.Serialize(new { day, requests = total.Requests, authorityScope = AuditAuthorityScopes.Platform }),
                    ct: CancellationToken.None);
            }
            if (!await IsTurnedOnAsync(ct))
            {
                return Unavailable();
            }

            connection.Settings = settings;
            return Result.Success();
        }

        logger.LogInformation("Assistant quota reservation deferred after concurrent writes");
        return Result.Failure(ErrorMessages.Assistant.ReservationConflict, ErrorType.Conflict);
    }

    private static Result ConfigurationConflict() =>
        Result.Failure(ErrorMessages.Assistant.ConfigurationConflict, ErrorType.Conflict);

    private static bool IsConflict(DbUpdateException ex) => ex is DbUpdateConcurrencyException
        || ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    private static AssistantUsage Counter(List<AssistantUsage> rows, Guid id, DateOnly day)
    {
        var counter = rows.SingleOrDefault(x => x.Id == id) ?? new AssistantUsage { Id = id, UserId = id == Guid.Empty ? null : id };
        if (counter.Day != day)
        {
            counter.Day = day;
            counter.Requests = 0;
        }
        return counter;
    }

    private static Result Unavailable() => Result.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound);

    /// <inheritdoc />
    public async Task<Result> SetEnabledAsync(Guid callerUserId, bool isEnabled, CancellationToken cancellationToken)
    {
        if (isEnabled)
        {
            var blocked = AssistantAvailabilityRules.FromConfiguration(Resolve(await TryReadAsync(cancellationToken)));

            if (blocked is AssistantAvailability.DisabledByEnvironment)
            {
                return Result.Failure(ErrorMessages.Assistant.DisabledByEnvironment, ErrorType.Validation);
            }

            if (blocked is AssistantAvailability.NotConfigured)
            {
                return Result.Failure(ErrorMessages.Assistant.NotConfigured, ErrorType.Validation);
            }
        }

        var changed = await WriteAsync(callerUserId, isEnabled, cancellationToken);

        if (changed)
        {
            // After the commit, with no request token: a disconnect must not drop the audit event.
            await auditService.LogAsync(
                isEnabled ? AuditActions.AdminEnableAssistant : AuditActions.AdminDisableAssistant,
                userId: callerUserId,
                metadata: JsonSerializer.Serialize(new
                {
                    enabled = isEnabled,
                    authorityScope = AuditAuthorityScopes.Platform
                }),
                ct: CancellationToken.None);
        }

        return Result.Success();
    }

    /// <summary>
    /// Writes the switch, retrying when a concurrent write wins the race. The last write wins.
    /// </summary>
    /// <returns><c>true</c> when the stored state changed.</returns>
    private async Task<bool> WriteAsync(Guid callerUserId, bool isEnabled, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            var setting = await dbContext.Set<AssistantSetting>()
                .FirstOrDefaultAsync(s => s.Id == AssistantSetting.SingletonId, cancellationToken);

            if (setting is not null && setting.IsEnabled == isEnabled)
            {
                return false;
            }

            if (setting is null)
            {
                setting = new AssistantSetting { Id = AssistantSetting.SingletonId };
                dbContext.Set<AssistantSetting>().Add(setting);
            }

            setting.IsEnabled = isEnabled;
            setting.ConnectionRevision = Guid.NewGuid();
            setting.Revision = Guid.NewGuid();
            setting.UpdatedAt = timeProvider.GetUtcNow().UtcDateTime;
            setting.UpdatedBy = callerUserId;

            try
            {
                await dbContext.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateException ex) when (attempt < MaxWriteAttempts)
            {
                // A concurrent first write inserted the row, or a concurrent change moved its version.
                logger.LogWarning(ex, "Assistant switch write conflicted on attempt {Attempt}, retrying", attempt);
                dbContext.Entry(setting).State = EntityState.Detached;
            }
        }
    }

    /// <summary>
    /// Reads the stored switch. Fails closed: a read failure is logged and treated as no row (off).
    /// </summary>
    private async Task<AssistantSetting?> TryReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await dbContext.Set<AssistantSetting>()
                .AsNoTracking()
                .FirstOrDefaultAsync(s => s.Id == AssistantSetting.SingletonId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to read the assistant switch, treating the assistant as off");
            return null;
        }
    }
}
