using System.Security.Cryptography;
using System.Text.Json;
using MyProject.Application.Cryptography;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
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
    IUserContext user,
    ITenantContext tenant,
    ILogger<AssistantSettingsService> logger,
    AssistantPersonalKeyService? personalKeys = null,
    IOptions<AssistantHistoryOptions>? historyOptions = null,
    IServiceProviderIsService? services = null,
    WorkspaceAssistantAccess? workspace = null,
    PlatformAssistantAccess? platform = null) : IAssistantSettingsService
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
                ModelGrants = catalog.ToDictionary(pair => pair.Key, pair =>
                    pair.Value.Models.ToDictionary(model => model, model => pair.Value.RequiredGrants(model).ToArray()))
            }
        };
    }

    private AssistantAvailability Availability(AssistantSetting? row, bool enabled)
    {
        var configured = options.Value.Enabled && options.Value.Catalog().Any(pair =>
            options.Value.PersonalKeysOn(row?.PersonalKeysEnabled) || Resolve(row, pair.Key, pair.Value.Models[0]).IsConfigured);
        return AssistantAvailabilityRules.Resolve(options.Value.Enabled, configured, enabled);
    }

    /// <inheritdoc />
    public async Task<AssistantStatusOutput> GetStatusAsync(CancellationToken ct)
    {
        if (tenant.Current.Kind == TenantScopeKind.Tenant)
        {
            var unavailable = new AssistantStatusOutput(false, null);
            return workspace is null ? unavailable : await workspace.ReadAsync(unavailable,
                (grant, token) => StatusAsync(grant.Deployment, grant, token), ct);
        }

        var row = options.Value.Enabled ? await TryReadAsync(ct) : null;
        return await StatusAsync(row, null, ct);
    }

    private async Task<AssistantStatusOutput> StatusAsync(AssistantSetting? row, WorkspaceAssistantGrant? grant,
        CancellationToken ct)
    {
        if (row is not { IsEnabled: true })
        {
            return new AssistantStatusOutput(false, null);
        }

        var models = new Dictionary<string, string[]>();
        var personal = new Dictionary<string, string[]>();
        var allowPersonal = grant?.PersonalKeys ?? (options.Value.PersonalKeysOn(row.PersonalKeysEnabled)
            && user.HasPermission(AppPermissions.Assistant.PersonalKeys));
        foreach (var (name, destination) in options.Value.Catalog())
        {
            var allowed = destination.Models.Where(model => grant is null
                ? destination.CanUse(model, user)
                : destination.RequiredGrants(model).All(grant.Allows)).ToArray();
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
            var shared = grant is null ? allowed : allowed.Where(model => grant.AllowsShared(destination, model)).ToArray();
            if (valid && shared.Length > 0)
            {
                models[name] = shared;
            }
            if (allowPersonal)
            {
                personal[name] = allowed;
            }
        }

        if (models.Count == 0 && personal.Count == 0)
        {
            return new AssistantStatusOutput(false, null);
        }

        var preferred = row.Provider ?? AssistantOptions.DefaultProvider;
        var provider = models.ContainsKey(preferred) ? preferred : models.Keys.FirstOrDefault() ?? personal.Keys.First();
        var choices = models.GetValueOrDefault(provider) ?? personal[provider];
        var selected = row.Model ?? options.Value.Model;
        var model = provider == preferred && choices.Contains(selected) ? selected : choices[0];
        var today = Today;
        var global = await dbContext.Set<AssistantUsage>().AsNoTracking()
            .Where(x => (x.Id == user.UserId || x.Id == Guid.Empty) && x.Day == today)
            .ToDictionaryAsync(x => x.Id, x => x.Requests, ct);
        var used = user.UserId is Guid owner && owner != Guid.Empty ? global.GetValueOrDefault(owner) : 0;
        var sharedLimitReached = global.GetValueOrDefault(Guid.Empty) >= row.DeploymentLimit;
        var userLimit = row.UserLimit;
        if (grant is not null)
        {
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
        }
        var tools = grant is null && options.Value.AllowTools && user.HasPermission(AppPermissions.Assistant.Tools)
            && user.HasPermission(AppPermissions.Jobs.View)
            && services?.IsService(typeof(MyProject.Application.Features.Jobs.IJobManagementService)) == true;
        return new AssistantStatusOutput(true, model)
        {
            Provider = provider,
            Models = models,
            PersonalModels = personal,
            ToolsEnabled = tools,
            ActionsEnabled = tools && options.Value.AllowActions && user.HasPermission(AppPermissions.Assistant.Actions)
                && user.HasPermission(AppPermissions.Jobs.Manage),
            MembershipId = grant?.MembershipId,
            SharedLimitReached = sharedLimitReached,
            UsedToday = used,
            UserLimit = userLimit,
            HistoryEnabled = grant?.History ?? (historyOptions?.Value.Enabled == true && user.HasPermission(AppPermissions.Assistant.History))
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

    private sealed class Credential
    {
        public required string Provider { get; init; }
        public required string Destination { get; init; }
        public required string Key { get; init; }
        public string Protocol { get; init; } = "Anthropic";
    }

    private DateOnly Today => DateOnly.FromDateTime(timeProvider.GetUtcNow().UtcDateTime);

    private AssistantOptions Resolve(AssistantSetting? row, string? name = null, string? selected = null, string? personalKey = null)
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
        if (personalKey is not null)
        {
            key = personalKey;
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

        var row = await TryReadAsync(cancellationToken);
        return row is { IsEnabled: true } && (connection.Revision is null || row.ConnectionRevision == connection.Revision)
            && (connection.PersonalKeyRevision is not Guid revision
                || (personalKeys is not null && connection.Provider is string name && await personalKeys.IsCurrentAsync(name, revision, cancellationToken)));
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
    public Task<Result> ReserveAsync(CancellationToken ct) => ReserveCoreAsync(null, ct);

    /// <inheritdoc />
    public Task<Result> ReserveAsync(AssistantQuestionInput question, CancellationToken ct) => ReserveCoreAsync(question, ct);

    private async Task<Result> ReserveCoreAsync(AssistantQuestionInput? question, CancellationToken ct)
    {
        connection.PersonalKeyRevision = null;
        connection.Settings = null;
        connection.Workspace = null;
        if (tenant.Current.Kind == TenantScopeKind.Tenant)
        {
            return await ReserveWorkspaceAsync(question, ct);
        }
        if (tenant.Current.Kind != TenantScopeKind.SingleTenant || user.UserId is not Guid id || id == Guid.Empty)
        {
            return Unavailable();
        }

        for (var attempt = 0; attempt < MaxWriteAttempts; attempt++)
        {
            var setting = await TryReadAsync(ct);
            var name = question?.Provider ?? setting?.Provider ?? AssistantOptions.DefaultProvider;
            var model = question?.Model ?? setting?.Model ?? options.Value.Model;
            if (setting is not { IsEnabled: true } || !options.Value.Enabled ||
                (question is not null && (question.Provider is null || question.Model is null)) ||
                !options.Value.Catalog().TryGetValue(name, out var destination) || !destination.CanUse(model, user))
            {
                return Unavailable();
            }

            string? personalKey = null;
            if (question?.PersonalKeyRevision is Guid revision)
            {
                if (personalKeys is null || (personalKey = await personalKeys.ResolveAsync(name, model, revision, ct)) is null)
                {
                    return Unavailable();
                }
            }

            var settings = Resolve(setting, name, model, personalKey);
            if (!settings.IsConfigured)
            {
                return Unavailable();
            }

            var day = Today;
            var rows = await dbContext.Set<AssistantUsage>().Where(x => x.Id == id || x.Id == Guid.Empty)
                .ToListAsync(ct);
            // A slower replica must not reset a budget already advanced by another server.
            if (rows.Any(row => row.Day > day))
            {
                return Result.Failure(ErrorMessages.Assistant.ReservationConflict, ErrorType.Conflict);
            }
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

            connection.Provider = name;
            connection.PersonalKeyRevision = question?.PersonalKeyRevision;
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
        if (counter.Day < day)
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
