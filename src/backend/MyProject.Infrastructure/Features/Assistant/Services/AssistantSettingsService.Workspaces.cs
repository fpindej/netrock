using Microsoft.EntityFrameworkCore;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Assistant.Extensions;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Assistant.Services;

internal sealed partial class AssistantSettingsService
{
    private async Task<Result> ReserveWorkspaceAsync(AssistantQuestionInput question, CancellationToken ct)
    {
        // A workspace never implicitly chooses another model, provider or payment source.
        if (workspace is null || question.Funding is not { } funding || question is not { Provider: { } name, Model: { } model }
            || !options.Value.Catalog().TryGetValue(name, out var destination) || !destination.Models.Contains(model))
        {
            return Unavailable();
        }

        AssistantOptions? selected = null;
        WorkspaceConnection? binding = null;
        Guid? revision = null;
        AssistantReservationOutcome? refusal = null;
        var usesHistory = question.ConversationId.HasValue;
        var outcome = await workspace.WriteAsync(async (grant, token) =>
        {
            refusal = null;
            if (!destination.RequiredGrants(model).All(grant.Allows) || (usesHistory && !grant.History)
                || (question.IsWorkspaceKeyTest && (!grant.Authority.IsOwner || funding.Source != AssistantFundingSource.Workspace)))
            {
                return false;
            }

            string? key = null;
            switch (funding.Source)
            {
                case AssistantFundingSource.Platform when grant.AllowsShared(destination, model)
                    && (funding.Revision is null || funding.Revision == grant.PlatformKeyRevision(name, destination)):
                    break;
                case AssistantFundingSource.Personal when grant.PersonalKeys && personalKeys is not null
                    && funding.Revision is Guid personal:
                    key = await personalKeys.ResolveWorkspaceKeyAsync(grant, name, model, personal, token);
                    break;
                case AssistantFundingSource.Workspace when grant.WorkspaceKeys && grant.AllowsShared(destination, model)
                    && workspaceKeys is not null && funding.Revision is Guid workspaceRevision:
                    var row = await dbContext.Set<AssistantWorkspaceKey>().AsNoTracking().SingleOrDefaultAsync(x =>
                        x.TenantId == grant.TenantId && x.Provider == name && x.Revision == workspaceRevision, token);
                    key = row is null ? null : workspaceKeys.Open(row, destination);
                    break;
                default:
                    return false;
            }

            var settings = Resolve(grant.Deployment, name, model, funding.Source, key);
            if (!settings.IsConfigured)
            {
                return false;
            }
            var limits = new AssistantRequestLimits(grant.Deployment.DeploymentLimit, grant.Deployment.UserLimit,
                grant.WorkspaceLimit, grant.MemberLimit);
            var reservation = await dbContext.ReserveAssistantRequestAsync(grant.TenantId, grant.UserId, limits, timeProvider, token);
            if (reservation.Outcome != AssistantReservationOutcome.Reserved)
            {
                refusal = reservation.Outcome;
                return false;
            }

            // Attribute the already serialized reservation. This aggregate cannot increase a quota or split it by payer.
            await dbContext.Database.ExecuteSqlAsync($"""
                INSERT INTO auth."AssistantFundingUsage" AS u ("TenantId", "Provider", "Model", "Source", "Day", "Requests")
                VALUES ({grant.TenantId}, {name}, {model}, {funding.Source.ToString()}, {reservation.Day}, 1)
                ON CONFLICT ("TenantId", "Source", "Provider", "Model") DO UPDATE
                    SET "Requests" = CASE WHEN u."Day" = EXCLUDED."Day" THEN u."Requests" + 1 ELSE 1 END,
                        "Day" = EXCLUDED."Day"
                """, token);
            if (question.IsWorkspaceKeyTest)
            {
                await dbContext.AppendWorkspaceAuditAsync(grant.TenantId, Guid.NewGuid(), grant.MembershipId,
                    "assistant_key.test_reserved", timeProvider.GetUtcNow().UtcDateTime, token, funding.Revision);
            }

            await AppendDeploymentMilestoneAsync(reservation, limits.Deployment, token);

            // Milestones disclose no provider, payer, question or other workspace's activity.
            var count = reservation.WorkspaceRequests;
            var milestone = count == limits.Workspace ? "exhausted" : count == 1 ? "first"
                : count == limits.Workspace / 2 ? "half" : null;
            if (milestone is not null)
            {
                await dbContext.AppendWorkspaceAuditAsync(grant.TenantId, Guid.NewGuid(), grant.MembershipId,
                    $"assistant.usage.{milestone}", timeProvider.GetUtcNow().UtcDateTime, token);
            }

            binding = new WorkspaceConnection(grant.TenantId, grant.MembershipId, grant.PolicyRevision, usesHistory, model,
                funding, question.IsWorkspaceKeyTest);
            revision = grant.Deployment.ConnectionRevision;
            selected = settings;
            return true;
        }, ct);

        if (outcome == WorkspaceWriteOutcome.Busy || refusal == AssistantReservationOutcome.ClockBehind)
        {
            return Result.Failure(ErrorMessages.Assistant.ReservationConflict, ErrorType.Conflict);
        }
        if (outcome != WorkspaceWriteOutcome.Success)
        {
            return refusal is null ? Unavailable()
                : Result.Failure(ErrorMessages.Assistant.QuotaExceeded, ErrorType.Validation);
        }

        // Publish only the successful attempt. Any provider I/O happens after the commit and outside retries.
        connection.Provider = name;
        connection.PersonalKeyRevision = funding.Source == AssistantFundingSource.Personal ? funding.Revision : null;
        connection.Revision = revision;
        connection.Workspace = binding;
        connection.Settings = selected;
        if (!await IsWorkspaceConnectionCurrentAsync(ct))
        {
            connection.Settings = null;
            connection.Workspace = null;
            return Unavailable();
        }
        return Result.Success();
    }

    // Reads only the nonsecret binding: the provider adapter releases the key before it sends.
    private Task<bool> IsWorkspaceConnectionCurrentAsync(CancellationToken ct)
    {
        if (workspace is null || connection.Workspace is not { Model: var model } expected
            || connection.Provider is not { } name
            || !options.Value.Catalog().TryGetValue(name, out var destination)
            || !destination.Models.Contains(model))
        {
            return Task.FromResult(false);
        }

        return workspace.ReadAsync(false, async (grant, token) =>
            grant.TenantId == expected.TenantId && grant.MembershipId == expected.MembershipId
            && grant.Deployment.ConnectionRevision == connection.Revision && grant.PolicyRevision == expected.PolicyRevision
            && (!expected.UsesHistory || grant.History) && destination.RequiredGrants(model).All(grant.Allows)
            && (!expected.OwnerTest || grant.Authority.IsOwner)
            && await grant.FundingIsCurrentAsync(dbContext, name, model, destination, expected.Funding, token), ct);
    }
}
