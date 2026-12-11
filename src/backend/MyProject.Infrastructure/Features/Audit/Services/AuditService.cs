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
/// audit instrumentation from breaking the main operation.
/// </summary>
internal class AuditService(
    MyProjectDbContext dbContext,
    TimeProvider timeProvider,
    ILogger<AuditService> logger) : IAuditService
{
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
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to log audit event '{Action}' for user '{UserId}'", action, userId);
            DetachUnsaved(auditEvent);
        }
    }

    /// <summary>
    /// Detaches an audit event whose save failed. The DbContext is scoped and shared with the calling operation, so
    /// leaving the entity <see cref="EntityState.Added"/> would make every later save in the request (for example
    /// session revocation after a password change) retry the failing insert and fail too. Never throws.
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
            .Where(e => e.UserId == userId || e.TargetEntityId == userId);

        var totalCount = await query.CountAsync(ct);

        var events = await query
            .OrderByDescending(e => e.CreatedAt)
            .Paginate(pageNumber, pageSize)
            .Select(e => new AuditEventOutput(
                e.Id,
                e.UserId,
                e.Action,
                e.TargetEntityType,
                e.TargetEntityId,
                e.Metadata,
                e.CreatedAt))
            .ToListAsync(ct);

        return new AuditEventListOutput(events, totalCount, pageNumber, pageSize);
    }
}
