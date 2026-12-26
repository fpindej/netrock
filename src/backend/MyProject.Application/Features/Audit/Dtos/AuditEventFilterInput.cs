namespace MyProject.Application.Features.Audit.Dtos;

/// <summary>
/// Filters and paging for a query across the whole audit log. Every filter is optional and set
/// filters combine with AND. Init-only properties, so a later filter (such as a tenant) can be
/// added without breaking callers.
/// </summary>
public record AuditEventFilterInput
{
    /// <summary>
    /// Only events performed by this user (<c>UserId</c>), or <c>null</c> for any actor.
    /// </summary>
    public Guid? ActorUserId { get; init; }

    /// <summary>
    /// Only events with this action (see <see cref="AuditActions"/>), or <c>null</c> for any action.
    /// </summary>
    public string? Action { get; init; }

    /// <summary>
    /// Only events targeting this entity type (see <see cref="AuditTargetTypes"/>), or <c>null</c> for any.
    /// </summary>
    public string? TargetEntityType { get; init; }

    /// <summary>
    /// Only events targeting this entity id, or <c>null</c> for any.
    /// </summary>
    public Guid? TargetEntityId { get; init; }

    /// <summary>
    /// Only events at or after this UTC instant, or <c>null</c> for no lower bound.
    /// </summary>
    public DateTime? From { get; init; }

    /// <summary>
    /// Only events at or before this UTC instant, or <c>null</c> for no upper bound.
    /// </summary>
    public DateTime? To { get; init; }

    /// <summary>
    /// The page number (1-based).
    /// </summary>
    public int PageNumber { get; init; } = 1;

    /// <summary>
    /// The number of items per page.
    /// </summary>
    public int PageSize { get; init; } = 10;
}
