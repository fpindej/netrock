using System.Text.Json;
using Microsoft.EntityFrameworkCore;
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
    ILogger<AssistantSettingsService> logger) : IAssistantSettingsService
{
    private const int MaxWriteAttempts = 3;

    /// <inheritdoc />
    public async Task<AssistantSettingsOutput> GetAsync(CancellationToken cancellationToken)
    {
        var setting = await TryReadAsync(cancellationToken);
        var isEnabled = setting?.IsEnabled ?? false;
        var settings = options.Value;

        return new AssistantSettingsOutput(
            isEnabled,
            AssistantAvailabilityRules.Resolve(settings, isEnabled),
            settings.IsConfigured ? settings.Model : null,
            setting?.UpdatedAt);
    }

    /// <inheritdoc />
    public async Task<bool> IsTurnedOnAsync(CancellationToken cancellationToken) =>
        (await TryReadAsync(cancellationToken))?.IsEnabled ?? false;

    /// <inheritdoc />
    public async Task<Result> SetEnabledAsync(Guid callerUserId, bool isEnabled, CancellationToken cancellationToken)
    {
        if (isEnabled)
        {
            var blocked = AssistantAvailabilityRules.FromConfiguration(options.Value);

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
