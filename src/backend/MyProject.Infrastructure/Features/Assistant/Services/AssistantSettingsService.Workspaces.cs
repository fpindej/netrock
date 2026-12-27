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
        if (workspace is null || question is not { Provider: { } name, Model: { } model }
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
                || (question.PersonalKeyRevision is null && !grant.AllowsShared(destination, model)))
            {
                return false;
            }

            string? key = null;
            if (question.PersonalKeyRevision is Guid personal)
            {
                if (personalKeys is null || !grant.PersonalKeys)
                {
                    return false;
                }
                key = await personalKeys.ResolveWorkspaceKeyAsync(grant, name, model, personal, token);
                if (key is null)
                {
                    return false;
                }
            }

            var settings = Resolve(grant.Deployment, name, model, key);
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

            binding = new WorkspaceConnection(grant.TenantId, grant.MembershipId, grant.PolicyRevision, usesHistory, model);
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
        connection.PersonalKeyRevision = question.PersonalKeyRevision;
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
            && (connection.PersonalKeyRevision is not Guid personal ? grant.AllowsShared(destination, model)
                : (grant.PersonalKeys &&
                await dbContext.Set<AssistantPersonalKey>().AnyAsync(k =>
                    k.UserId == grant.UserId && k.Provider == name && k.Revision == personal, token))), ct);
    }
}
