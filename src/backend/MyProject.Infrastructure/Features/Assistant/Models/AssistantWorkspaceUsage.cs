namespace MyProject.Infrastructure.Features.Assistant.Models;

/// <summary>
/// Rolling UTC day counter inside one workspace: one row for the workspace total and one per account. Keyed by
/// account, not membership, so leaving and rejoining continues the same day's budget.
/// </summary>
internal sealed class AssistantWorkspaceUsage
{
    /// <summary>Workspace that owns this counter.</summary>
    public Guid TenantId { get; set; }

    /// <summary>Global account, or the empty GUID for the workspace total.</summary>
    public Guid AccountId { get; set; }

    /// <summary>Cascade owner for account counters, equal to <see cref="AccountId"/>. The workspace total has none.</summary>
    public Guid? UserId { get; set; }

    /// <summary>UTC budget day.</summary>
    public DateOnly Day { get; set; }

    /// <summary>Requests reserved on <see cref="Day"/>, including failures.</summary>
    public int Requests { get; set; }
}
