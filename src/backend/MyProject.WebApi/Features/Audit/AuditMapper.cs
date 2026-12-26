using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Audit.Dtos;
using MyProject.WebApi.Features.Audit.Dtos;
using MyProject.WebApi.Features.Audit.Dtos.ListAuditEvents;
using MyProject.WebApi.Features.Audit.Dtos.SearchAuditEvents;

namespace MyProject.WebApi.Features.Audit;

/// <summary>
/// Maps between audit Application layer DTOs and WebApi response DTOs.
/// </summary>
internal static class AuditMapper
{
    /// <summary>
    /// Maps an <see cref="AuditEventOutput"/> to an <see cref="AuditEventResponse"/>.
    /// </summary>
    public static AuditEventResponse ToResponse(this AuditEventOutput output) => new()
    {
        Id = output.Id,
        UserId = output.UserId,
        Action = output.Action,
        TargetEntityType = output.TargetEntityType,
        TargetEntityId = output.TargetEntityId,
        Metadata = output.Metadata,
        CreatedAt = output.CreatedAt
    };

    /// <summary>
    /// Maps a <see cref="SearchAuditEventsRequest"/> to an <see cref="AuditEventFilterInput"/>, converting the
    /// date range to UTC.
    /// </summary>
    public static AuditEventFilterInput ToInput(this SearchAuditEventsRequest request) => new()
    {
        ActorUserId = request.ActorUserId,
        Action = request.Action,
        TargetEntityType = request.TargetEntityType,
        TargetEntityId = request.TargetEntityId,
        From = request.From?.UtcDateTime,
        To = request.To?.UtcDateTime,
        PageNumber = request.PageNumber,
        PageSize = request.PageSize
    };

    /// <summary>
    /// Maps an <see cref="AuditEventListOutput"/> to a <see cref="ListAuditEventsResponse"/>.
    /// </summary>
    public static ListAuditEventsResponse ToResponse(this AuditEventListOutput output) => new()
    {
        Items = output.Events.Select(e => e.ToResponse()).ToList(),
        TotalCount = output.TotalCount,
        PageNumber = output.PageNumber,
        PageSize = output.PageSize
    };

    /// <summary>
    /// Returns a copy without metadata an administrator typed as free text (the reason for disabling
    /// two-factor authentication), which can contain anyone's personal data. For callers without
    /// <c>users.view_pii</c>. All other metadata is built by the server from codes, names and masked emails.
    /// </summary>
    public static ListAuditEventsResponse WithMaskedPii(this ListAuditEventsResponse response) => new()
    {
        Items = response.Items.Select(e => e.Action == AuditActions.AdminDisableTwoFactor
            ? new AuditEventResponse
            {
                Id = e.Id,
                UserId = e.UserId,
                Action = e.Action,
                TargetEntityType = e.TargetEntityType,
                TargetEntityId = e.TargetEntityId,
                CreatedAt = e.CreatedAt
            }
            : e).ToList(),
        TotalCount = response.TotalCount,
        PageNumber = response.PageNumber,
        PageSize = response.PageSize
    };
}
