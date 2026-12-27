using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Features.Audit;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Assistant.Extensions;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Assistant.Services;

internal sealed partial class AssistantSettingsService
{
    /// <inheritdoc />
    public async Task<Result> ReserveConnectionTestAsync(CancellationToken ct)
    {
        connection.PersonalKeyRevision = null;
        connection.Settings = null;
        connection.Workspace = null;
        connection.Provider = null;
        connection.Revision = null;
        // Platform requests enter no tenant scope. A workspace or legacy scope can never reach the operator test.
        if (tenant.Current.Kind != TenantScopeKind.Unresolved || platform is null)
        {
            return Unavailable();
        }

        // The saved connection only: never a caller's choice, personal key, history, membership or workspace counter.
        AssistantOptions? selected = null;
        string? name = null;
        Guid? revision = null;
        AssistantReservationOutcome? refusal = null;
        var outcome = await platform.WriteAsync(AppPermissions.AssistantSettings.Manage, async (actorId, row, token) =>
        {
            refusal = null;
            if (!options.Value.Enabled || row is not { IsEnabled: true })
            {
                return false;
            }

            var provider = row.Provider ?? AssistantOptions.DefaultProvider;
            var model = row.Model ?? options.Value.Model;
            // The platform test sends one fixed prompt and discards the reply. It tests the configured
            // destination only. Member model grants are evaluated separately for workspace chat.
            if (!options.Value.Catalog().TryGetValue(provider, out var destination) || !destination.Models.Contains(model))
            {
                return false;
            }

            var settings = Resolve(row, provider, model);
            if (!settings.IsConfigured)
            {
                return false;
            }

            var reservation = await dbContext.ReservePlatformAssistantRequestAsync(actorId, row.DeploymentLimit,
                row.UserLimit, timeProvider, token);
            if (reservation.Outcome != AssistantReservationOutcome.Reserved)
            {
                refusal = reservation.Outcome;
                return false;
            }

            // The same usage milestones as every other deployment reservation, committed with the counters.
            var total = reservation.DeploymentRequests;
            if (total == 1 || total == row.DeploymentLimit / 2 || total == row.DeploymentLimit)
            {
                await AppendUsageMilestoneAsync(reservation.Day, total, token);
            }

            name = provider;
            revision = row.ConnectionRevision;
            selected = settings;
            return true;
        }, ct);

        switch (outcome)
        {
            case PlatformAssistantOutcome.Unauthenticated:
                return Result.Failure(ErrorMessages.Auth.NotAuthenticated, ErrorType.Unauthorized);
            case PlatformAssistantOutcome.Forbidden:
                return Result.Failure(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden);
            case PlatformAssistantOutcome.Busy:
                return Result.Failure(ErrorMessages.Assistant.ReservationConflict, ErrorType.Conflict);
            case PlatformAssistantOutcome.Refused:
                return refusal switch
                {
                    null => Unavailable(),
                    AssistantReservationOutcome.ClockBehind =>
                        Result.Failure(ErrorMessages.Assistant.ReservationConflict, ErrorType.Conflict),
                    _ => Result.Failure(ErrorMessages.Assistant.QuotaExceeded, ErrorType.Validation)
                };
        }

        // Publish only the committed attempt. The provider call happens after the commit and outside retries.
        connection.Provider = name;
        connection.Revision = revision;
        connection.Settings = selected;
        if (!await IsTurnedOnAsync(ct))
        {
            connection.Settings = null;
            return Unavailable();
        }
        return Result.Success();
    }

    private async Task AppendUsageMilestoneAsync(DateOnly day, int requests, CancellationToken ct)
    {
        var metadata = JsonSerializer.Serialize(new { day, requests, authorityScope = AuditAuthorityScopes.Platform });
        var inserted = await dbContext.Database.ExecuteSqlAsync($"""
            INSERT INTO audit."AuditEvents" ("Id", "Action", "Metadata", "CreatedAt")
            VALUES ({Guid.NewGuid()}, {AuditActions.AssistantUsage}, {metadata}::jsonb, {timeProvider.GetUtcNow().UtcDateTime})
            """, ct);
        if (inserted != 1)
        {
            throw new InvalidOperationException("The assistant usage milestone was not recorded.");
        }
    }
}
