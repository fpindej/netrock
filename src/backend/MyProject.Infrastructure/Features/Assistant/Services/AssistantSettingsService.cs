using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MyProject.Application.Cryptography;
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
internal sealed partial class AssistantSettingsService(
    MyProjectDbContext dbContext,
    IOptions<AssistantOptions> options,
    IAuditService auditService,
    TimeProvider timeProvider,
    AssistantConnection connection,
    [FromKeyedServices(AssistantOptions.SectionName)] ISecretEncryptionService encryption,
    IMemoryCache cache,
    ITenantContext tenant,
    ILogger<AssistantSettingsService> logger,
    AssistantPersonalKeyService? personalKeys = null,
    WorkspaceAssistantAccess? workspace = null,
    PlatformAssistantAccess? platform = null,
    AssistantWorkspaceKeyCodec? workspaceKeys = null) : IAssistantSettingsService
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
            Availability(setting, isEnabled),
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
            {
                KeyProviders = CredentialProviders(setting),
                PersonalKeysEnabled = options.Value.PersonalKeysOn(setting?.PersonalKeysEnabled),
                CanEnablePersonalKeys = options.Value.CanEnablePersonalKeys,
                WorkspaceKeysAllowed = options.Value.Enabled && options.Value.AllowWorkspaceKeys,
                ModelGrants = catalog.ToDictionary(pair => pair.Key, pair =>
                    pair.Value.Models.ToDictionary(model => model, model => pair.Value.RequiredGrants(model).ToArray()))
            }
        };
    }

    private AssistantAvailability Availability(AssistantSetting? row, bool enabled)
    {
        var configured = options.Value.Enabled && options.Value.Catalog().Any(pair =>
            options.Value.AllowWorkspaceKeys || options.Value.PersonalKeysOn(row?.PersonalKeysEnabled) || Resolve(row, pair.Key, pair.Value.Models[0]).IsConfigured);
        return AssistantAvailabilityRules.Resolve(options.Value.Enabled, configured, enabled);
    }

    /// <inheritdoc />
    public async Task<AssistantStatusOutput> GetStatusAsync(CancellationToken ct)
    {
        var unavailable = new AssistantStatusOutput(false, null);
        return tenant.Current.Kind != TenantScopeKind.Tenant || workspace is null ? unavailable
            : await workspace.ReadAsync(unavailable, StatusAsync, ct);
    }

    private async Task<AssistantStatusOutput> StatusAsync(WorkspaceAssistantGrant grant, CancellationToken ct)
    {
        var row = grant.Deployment;
        var models = new Dictionary<string, string[]>();
        var personal = new Dictionary<string, string[]>();
        var funded = new Dictionary<string, string[]>();
        var revisions = new Dictionary<string, Guid>();
        var platformRevisions = new Dictionary<string, Guid>();
        var premium = new Dictionary<string, string[]>();
        var restricted = new Dictionary<string, string[]>();
        var saved = grant.WorkspaceKeys && workspaceKeys is not null
            ? await dbContext.Set<AssistantWorkspaceKey>().AsNoTracking()
                .Where(x => x.TenantId == grant.TenantId && x.EncryptedKey != null).ToDictionaryAsync(x => x.Provider, ct)
            : new Dictionary<string, AssistantWorkspaceKey>();
        foreach (var (name, destination) in options.Value.Catalog())
        {
            var allowed = destination.Models.Where(model => destination.RequiredGrants(model).All(grant.Allows)).ToArray();
            if (allowed.Length == 0)
            {
                continue;
            }

            // Only cache key validity. Authorization is evaluated per caller, outside the cache.
            var valid = cache.GetOrCreate((typeof(AssistantSetting), row.ConnectionRevision, name, destination.BaseUrl,
                destination.Protocol, row.Destination, row.EncryptedKey, row.OtherConnections), entry =>
            {
                entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1);
                return Resolve(row, name, allowed[0]).IsConfigured;
            });
            var shared = allowed.Where(model => grant.AllowsShared(destination, model)).ToArray();
            if (valid && shared.Length > 0)
            {
                models[name] = shared;
                platformRevisions[name] = grant.PlatformKeyRevision(name, destination);
            }
            if (grant.PersonalKeys)
            {
                personal[name] = allowed;
            }
            if (shared.Length > 0 && saved.TryGetValue(name, out var key) && cache.GetOrCreate(
                (typeof(AssistantWorkspaceKey), grant.TenantId, name, key.Revision, key.EncryptedKey, destination.BaseUrl,
                    destination.Protocol), entry =>
                {
                    entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(1);
                    return workspaceKeys?.Open(key, destination) is not null;
                }))
            {
                funded[name] = shared;
                revisions[name] = key.Revision;
            }
            var visible = personal.GetValueOrDefault(name) ?? models.GetValueOrDefault(name) ?? funded.GetValueOrDefault(name);
            if (visible is not null)
            {
                premium[name] = visible.Intersect(destination.PremiumModels).ToArray();
                restricted[name] = visible.Intersect(destination.RestrictedModels).ToArray();
            }
        }

        if (models.Count == 0 && personal.Count == 0 && funded.Count == 0)
        {
            return new AssistantStatusOutput(false, null);
        }

        var preferred = row.Provider ?? AssistantOptions.DefaultProvider;
        var provider = models.ContainsKey(preferred) ? preferred : models.Keys.FirstOrDefault() ?? personal.Keys.FirstOrDefault() ?? funded.Keys.First();
        var choices = models.GetValueOrDefault(provider) ?? personal.GetValueOrDefault(provider) ?? funded[provider];
        var selected = row.Model ?? options.Value.Model;
        var model = provider == preferred && choices.Contains(selected) ? selected : choices[0];
        var today = Today;
        var global = await dbContext.Set<AssistantUsage>().AsNoTracking()
            .Where(x => (x.Id == grant.UserId || x.Id == Guid.Empty) && x.Day == today)
            .ToDictionaryAsync(x => x.Id, x => x.Requests, ct);
        var used = global.GetValueOrDefault(grant.UserId);
        var sharedLimitReached = global.GetValueOrDefault(Guid.Empty) >= row.DeploymentLimit;
        var userLimit = row.UserLimit;
        // Report the tighter remaining personal budget. Never disclose another member's usage.
        var local = await dbContext.Set<AssistantWorkspaceUsage>().AsNoTracking()
            .Where(x => x.TenantId == grant.TenantId && (x.AccountId == grant.UserId || x.AccountId == Guid.Empty)
                && x.Day == today)
            .ToDictionaryAsync(x => x.AccountId, x => x.Requests, ct);
        sharedLimitReached |= local.GetValueOrDefault(Guid.Empty) >= grant.WorkspaceLimit;
        var localUsed = local.GetValueOrDefault(grant.UserId);
        if (grant.MemberLimit - localUsed < userLimit - used)
        {
            (used, userLimit) = (localUsed, grant.MemberLimit);
        }
        return new AssistantStatusOutput(true, model)
        {
            Provider = provider,
            Models = models,
            PersonalModels = personal,
            WorkspaceModels = funded,
            WorkspaceKeyRevisions = revisions,
            PlatformKeyRevisions = platformRevisions,
            PremiumModels = premium,
            RestrictedModels = restricted,
            MembershipId = grant.MembershipId,
            SharedLimitReached = sharedLimitReached,
            UsedToday = used,
            UserLimit = userLimit,
            HistoryEnabled = grant.History
        };
    }

    // The active connection retains its original columns. Other connections carry only sealed keys
    // and destination bindings, including explicit revocations, across changes of the default.
    private sealed record SavedConnection(string? Destination, string? EncryptedKey);

    private static Dictionary<string, SavedConnection>? Others(AssistantSetting row)
    {
        if (row.OtherConnections is null)
        {
            return [];
        }
        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, SavedConnection>>(row.OtherConnections);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private string[] CredentialProviders(AssistantSetting? row)
    {
        var saved = row is null ? [] : Others(row) ?? [];
        saved[row?.Provider ?? AssistantOptions.DefaultProvider] = new(row?.Destination, row?.EncryptedKey);
        return saved.Where(pair => pair.Value.EncryptedKey is not null ||
                (pair.Key == AssistantOptions.DefaultProvider && pair.Value.Destination is null && options.Value.IsConfigured))
            .Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
    }

    private static SavedConnection? Stored(AssistantSetting? row, string provider)
    {
        if (provider == (row?.Provider ?? AssistantOptions.DefaultProvider))
        {
            return new SavedConnection(row?.Destination, row?.EncryptedKey);
        }
        return row is null ? null : Others(row)?.GetValueOrDefault(provider);
    }

    /// <summary>
    /// Bind an explicit platform selection to the effective stored connection or environment default.
    /// Key the revision so the public token cannot be used as a fingerprint of a provider secret.
    /// </summary>
    internal static Guid PlatformKeyRevision(AssistantSetting row, AssistantOptions defaults, string provider,
        AssistantDestination destination)
    {
        var stored = Stored(row, provider);
        var input = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Purpose = "assistant-platform-revision/v1",
            Provider = provider,
            destination.BaseUrl,
            destination.Protocol,
            Stored = stored,
            EnvironmentKey = stored is { Destination: null } && provider == AssistantOptions.DefaultProvider
                ? defaults.ApiKey : null
        });
        var tag = HMACSHA256.HashData(Encoding.UTF8.GetBytes(defaults.EncryptionKey), input);
        return new Guid(tag.AsSpan(0, 16));
    }

    private sealed class Credential
    {
        public required string Provider { get; init; }
        public required string Destination { get; init; }
        public required string Key { get; init; }
        public string Protocol { get; init; } = "Anthropic";
    }

    private DateOnly Today => DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);

    private AssistantOptions Resolve(AssistantSetting? row, string? name = null, string? selected = null,
        AssistantFundingSource source = AssistantFundingSource.Platform, string? selectedKey = null)
    {
        var defaults = options.Value;
        var provider = name ?? row?.Provider ?? AssistantOptions.DefaultProvider;
        var model = selected ?? row?.Model ?? defaults.Model;
        if (!defaults.Catalog().TryGetValue(provider, out var destination) || !destination.Models.Contains(model))
        {
            return new AssistantOptions { Enabled = defaults.Enabled };
        }

        var key = string.Empty;
        var stored = Stored(row, provider);
        if (source != AssistantFundingSource.Platform)
        {
            // Never consult a platform credential when the member chose a different payer.
            key = selectedKey ?? string.Empty;
        }
        else if (stored is { Destination: null } && provider == AssistantOptions.DefaultProvider)
        {
            key = defaults.ApiKey;
        }
        else if (stored?.Destination == destination.BaseUrl && stored.EncryptedKey is { } encrypted)
        {
            try
            {
                // Authenticate the provider and URL inside the encrypted value too. A copied
                // ciphertext (including one from another feature) cannot be used as a key.
                var credential = JsonSerializer.Deserialize<Credential>(encryption.Decrypt(encrypted));
                if (credential?.Provider == provider && credential.Destination == destination.BaseUrl && credential.Protocol == destination.Protocol)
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
            Protocol = destination.Protocol,
            ApiKey = key,
            Timeout = defaults.Timeout,
            Effort = defaults.Effort,
            MaxOutputTokens = defaults.MaxOutputTokens
        };
    }

    /// <inheritdoc />
    public async Task<bool> IsTurnedOnAsync(CancellationToken cancellationToken)
    {
        if (tenant.Current.Kind == TenantScopeKind.Tenant || connection.Workspace is not null)
        {
            return await IsWorkspaceConnectionCurrentAsync(cancellationToken);
        }

        // Outside a workspace only the platform connection test runs, and it never uses a personal key.
        var row = await TryReadAsync(cancellationToken);
        return row is { IsEnabled: true } && connection.PersonalKeyRevision is null
            && (connection.Revision is null || row.ConnectionRevision == connection.Revision);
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
        var selecting = !input.Revoke && (input.Provider is not null || input.Model is not null);
        var personalBefore = options.Value.PersonalKeysOn(setting.PersonalKeysEnabled);
        if (setting.Revision != input.Revision)
        {
            return ConfigurationConflict();
        }

        if ((input.Revoke && (input.Model is not null || input.ApiKey is not null || input.UseEnvironmentKey))
            || userLimit > deploymentLimit || (input.ApiKey is not null && !options.Value.Enabled)
            || (input.UseEnvironmentKey && (provider != AssistantOptions.DefaultProvider || !options.Value.IsConfigured))
            || ((selecting || input.ApiKey is not null) && target?.Models.Contains(model) != true)
            || (input.PersonalKeysEnabled == true && !options.Value.CanEnablePersonalKeys))
        {
            return Result.Failure(ErrorMessages.Assistant.InvalidConfiguration, ErrorType.Validation);
        }

        // Credentials never move between providers, even when both share a gateway.
        var previousProvider = setting.Provider ?? AssistantOptions.DefaultProvider;
        var changedProvider = provider != previousProvider;
        if (changedProvider)
        {
            if (Others(setting) is not { } others)
            {
                return Result.Failure(ErrorMessages.Assistant.InvalidConfiguration, ErrorType.Validation);
            }
            if (input.Revoke)
            {
                if (!others.ContainsKey(provider))
                {
                    return Result.Failure(ErrorMessages.Assistant.InvalidConfiguration, ErrorType.Validation);
                }
                // A tombstone prevents automatic fallback to the environment credential.
                others[provider] = new(string.Empty, null);
            }
            else
            {
                others[previousProvider] = new(setting.Destination, setting.EncryptedKey);
                others.Remove(provider, out var saved);
                setting.Destination = saved?.Destination;
                setting.EncryptedKey = saved?.EncryptedKey;
            }
            setting.OtherConnections = JsonSerializer.Serialize(others);
        }
        if (input.UseEnvironmentKey)
        {
            setting.Destination = null;
            setting.EncryptedKey = null;
        }
        else if ((input.Revoke && !changedProvider) || input.ApiKey is not null)
        {
            setting.Destination = target?.BaseUrl ?? string.Empty;
            setting.EncryptedKey = input.ApiKey is null ? null : encryption.Encrypt(JsonSerializer.Serialize(
                new Credential { Provider = provider, Destination = setting.Destination, Protocol = target!.Protocol, Key = input.ApiKey }));
        }
        if (selecting)
        {
            setting.Provider = provider;
            setting.Model = model;
        }
        if (input.PersonalKeysEnabled is bool personalChoice)
        {
            setting.PersonalKeysEnabled = personalChoice;
        }
        var personalAfter = options.Value.PersonalKeysOn(setting.PersonalKeysEnabled);
        // A new connection revision stops in-flight answers, so off then on cannot resume an earlier request.
        if (selecting || input.UseEnvironmentKey || input.Revoke || input.ApiKey is not null || personalAfter != personalBefore)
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
                model = input.Revoke ? null : model,
                previousProvider = changedProvider && selecting ? previousProvider : null,
                retainedPreviousKey = changedProvider && selecting && CredentialProviders(setting).Contains(previousProvider),
                userLimit,
                deploymentLimit,
                credential = input.UseEnvironmentKey ? "environment" : input.ApiKey is not null ? "rotated" : input.Revoke ? "revoked" : "unchanged",
                personalKeys = personalAfter != personalBefore ? (personalAfter ? "enabled" : "disabled") : "unchanged",
                authorityScope = AuditAuthorityScopes.Platform
            }), ct: CancellationToken.None);
        return Result.Success();
    }

    /// <inheritdoc />
    public async Task<Result> ReserveAsync(AssistantQuestionInput question, CancellationToken ct)
    {
        connection.PersonalKeyRevision = null;
        connection.Settings = null;
        connection.Workspace = null;
        return tenant.Current.Kind == TenantScopeKind.Tenant ? await ReserveWorkspaceAsync(question, ct) : Unavailable();
    }

    private static Result ConfigurationConflict() =>
        Result.Failure(ErrorMessages.Assistant.ConfigurationConflict, ErrorType.Conflict);

    private static bool IsConflict(DbUpdateException ex) => ex is DbUpdateConcurrencyException
        || ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation };

    private static Result Unavailable() => Result.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound);

    /// <inheritdoc />
    public async Task<Result> SetEnabledAsync(Guid callerUserId, bool isEnabled, CancellationToken cancellationToken)
    {
        if (isEnabled)
        {
            var blocked = Availability(await TryReadAsync(cancellationToken), true);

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
