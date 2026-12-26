namespace MyProject.Infrastructure.Features.Assistant.Models;

/// <summary>Rolling UTC day counter. One row per single-tenant user and one deployment total.</summary>
internal sealed class AssistantUsage
{
    /// <summary>Server-resolved user, or the empty GUID for the deployment.</summary>
    public Guid Id { get; set; }
    /// <summary>UTC budget day.</summary>
    public DateOnly Day { get; set; }
    /// <summary>Requests reserved, including failures.</summary>
    public int Requests { get; set; }
    /// <summary>Optimistic concurrency token.</summary>
    public Guid Revision { get; set; }

    /// <summary>Cascade owner for user counters. The deployment total has no owner.</summary>
    public Guid? UserId { get; set; }
}
