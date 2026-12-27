using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Audit.Dtos;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Persistence.Extensions;

namespace MyProject.Infrastructure.Features.Audit.Services;

/// <summary>
/// Append-only audit log service. <see cref="LogAsync"/> never throws to prevent
/// audit instrumentation from breaking the main operation. An event whose save is cancelled by the caller stays
/// tracked so a later save on the shared scoped context persists it; an event whose save fails is detached.
/// </summary>
internal class AuditService(
    MyProjectDbContext dbContext,
    TimeProvider timeProvider,
    ILogger<AuditService> logger) : IAuditService
{
    // Offline recovery has no application actor. Keep staff references, database login and peer
    // IDs in the permanent receipt only, including when the target reads their own activity.
    private static readonly Expression<Func<AuditEvent, AuditEventOutput>> PublicEvent = e => new AuditEventOutput(
        e.Id,
        e.UserId,
        e.Action,
        e.TargetEntityType,
        e.TargetEntityId,
        // Keep the workspace and replacement IDs on the immutable receipt. A nominee can
        // read personal activity after cancellation, even without any workspace access.
        // Lifecycle receipts keep the workspace ID in the stored receipt only, like nominations.
        (e.Action == AuditActions.AdminUnlockUser && e.UserId == null)
            || e.Action == AuditActions.AdminEnableMultipleWorkspaces
            || e.Action == AuditActions.AdminCreateWorkspace
            || e.Action == AuditActions.AdminIssueWorkspaceOwnerOffer
            || e.Action == AuditActions.AdminCancelWorkspaceOwnerOffer
            || e.Action == AuditActions.AdminSuspendWorkspace
            || e.Action == AuditActions.AdminResumeWorkspace
            || e.Action == AuditActions.AdminStartWorkspaceSupport
            || e.Action == AuditActions.AdminExitWorkspaceSupport
            || e.Action == AuditActions.AdminRevokeWorkspaceSupport
            || e.Action == AuditActions.ExpireWorkspaceSupport ? null : e.Metadata,
        e.CreatedAt);

    /// <inheritdoc />
    public async Task LogAsync(
        string action,
        Guid? userId = null,
        string? targetEntityType = null,
        Guid? targetEntityId = null,
        string? metadata = null,
        CancellationToken ct = default)
    {
        AuditEvent? auditEvent = null;

        try
        {
            auditEvent = new AuditEvent
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                Action = action,
                TargetEntityType = targetEntityType,
                TargetEntityId = targetEntityId,
                Metadata = metadata,
                CreatedAt = timeProvider.GetUtcNow().UtcDateTime
            };

            dbContext.AuditEvents.Add(auditEvent);
            await dbContext.SaveChangesAsync(ct);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            // The caller cancelled (for example a client disconnect), the insert itself did not fail. Keep the event
            // Added so a later non-cancellable save on the shared context (session revocation) still persists it.
            logger.LogWarning(ex, "Audit event '{Action}' for user '{AuditUserId}' was cancelled and left pending",
                action, userId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to log audit event '{Action}' for user '{AuditUserId}'", action, userId);
            DetachUnsaved(auditEvent);
        }
    }

    /// <summary>
    /// Detaches an audit event whose save failed. The DbContext is scoped and shared with the calling operation, so
    /// leaving the entity <see cref="EntityState.Added"/> would make every later save in the request (for example
    /// session revocation after a password change) retry the failing insert and fail too. Not used for caller
    /// cancellation, where the event stays Added so a later non-cancellable save can complete it. Never throws.
    /// </summary>
    private void DetachUnsaved(AuditEvent? auditEvent)
    {
        if (auditEvent is null)
        {
            return;
        }

        try
        {
            dbContext.Entry(auditEvent).State = EntityState.Detached;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to detach unsaved audit event '{AuditEventId}'", auditEvent.Id);
        }
    }

    /// <inheritdoc />
    public async Task<AuditEventListOutput> GetUserAuditEventsAsync(
        Guid userId,
        int pageNumber,
        int pageSize,
        CancellationToken ct = default)
    {
        var query = dbContext.AuditEvents
            .AsNoTracking()
            .Where(e => e.UserId == userId
                        || (e.TargetEntityType == AuditTargetTypes.User && e.TargetEntityId == userId));

        var totalCount = await query.CountAsync(ct);

        var events = await query
            .OrderByDescending(e => e.CreatedAt)
            .ThenByDescending(e => e.Id)
            .Paginate(pageNumber, pageSize)
            .Select(PublicEvent)
            .ToListAsync(ct);

        return new AuditEventListOutput(events, totalCount, pageNumber, pageSize);
    }

    /// <inheritdoc />
    public async Task<AuditEventListOutput> ListAuditEventsAsync(
        AuditEventFilterInput input,
        CancellationToken ct = default)
    {
        var query = dbContext.AuditEvents.AsNoTracking();

        if (input.ActorUserId is { } actorUserId)
        {
            query = query.Where(e => e.UserId == actorUserId);
        }

        if (input.Action is { } action)
        {
            query = query.Where(e => e.Action == action);
        }

        if (input.TargetEntityType is { } targetEntityType)
        {
            query = query.Where(e => e.TargetEntityType == targetEntityType);
        }

        if (input.TargetEntityId is { } targetEntityId)
        {
            query = query.Where(e => e.TargetEntityId == targetEntityId);
        }

        if (input.From is { } from)
        {
            query = query.Where(e => e.CreatedAt >= from);
        }

        if (input.To is { } to)
        {
            query = query.Where(e => e.CreatedAt <= to);
        }

        var totalCount = await query.CountAsync(ct);

        var events = await query
            .OrderByDescending(e => e.CreatedAt)
            .ThenByDescending(e => e.Id)
            .Paginate(input.PageNumber, input.PageSize)
            .Select(PublicEvent)
            .ToListAsync(ct);

        return new AuditEventListOutput(events, totalCount, input.PageNumber, input.PageSize);
    }
}
