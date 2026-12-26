using System.ComponentModel;
using JetBrains.Annotations;
using MyProject.WebApi.Shared;

namespace MyProject.WebApi.Features.Audit.Dtos.SearchAuditEvents;

/// <summary>
/// Request parameters for searching the audit log across all users. Every filter is optional and set
/// filters combine with AND.
/// </summary>
public class SearchAuditEventsRequest : PaginatedRequest
{
    /// <summary>
    /// Only events performed by this user.
    /// </summary>
    [Description("Only events performed by this user.")]
    public Guid? ActorUserId { get; [UsedImplicitly] set; }

    /// <summary>
    /// Only events with this action (an audit action name such as AdminSetRolePermissions).
    /// </summary>
    [Description("Only events with this action (an audit action name such as AdminSetRolePermissions).")]
    public string? Action { get; [UsedImplicitly] set; }

    /// <summary>
    /// Only events targeting this entity type (User or Role).
    /// </summary>
    [Description("Only events targeting this entity type (User or Role).")]
    public string? TargetEntityType { get; [UsedImplicitly] set; }

    /// <summary>
    /// Only events targeting this entity id.
    /// </summary>
    [Description("Only events targeting this entity id.")]
    public Guid? TargetEntityId { get; [UsedImplicitly] set; }

    /// <summary>
    /// Only events at or after this instant (ISO 8601 with an offset).
    /// </summary>
    [Description("Only events at or after this instant (ISO 8601 with an offset).")]
    public DateTimeOffset? From { get; [UsedImplicitly] set; }

    /// <summary>
    /// Only events at or before this instant (ISO 8601 with an offset). Must not be before from.
    /// </summary>
    [Description("Only events at or before this instant (ISO 8601 with an offset). Must not be before from.")]
    public DateTimeOffset? To { get; [UsedImplicitly] set; }
}
