namespace MyProject.Application.Features.Assistant.Dtos;

/// <summary>
/// Whether the assistant can answer for users right now.
/// </summary>
/// <param name="IsAvailable">Whether the environment, the provider configuration and the switch all allow it.</param>
/// <param name="Model">The configured model when available; otherwise <c>null</c>.</param>
public sealed record AssistantStatusOutput(bool IsAvailable, string? Model)
{
    /// <summary>Public name of the selected provider.</summary>
    public string? Provider { get; init; }
    /// <summary>Available deployment models after authorization.</summary>
    public Dictionary<string, string[]>? Models { get; init; }
    /// <summary>Models allowed with a personal credential.</summary>
    public Dictionary<string, string[]>? PersonalModels { get; init; }
    /// <summary>Approved models payable by this workspace.</summary>
    public Dictionary<string, string[]>? WorkspaceModels { get; init; }
    /// <summary>Revision of each available workspace credential.</summary>
    public Dictionary<string, Guid>? WorkspaceKeyRevisions { get; init; }
    /// <summary>Revision of each available platform credential.</summary>
    public Dictionary<string, Guid>? PlatformKeyRevisions { get; init; }
    /// <summary>Visible models requiring the premium grant.</summary>
    public Dictionary<string, string[]>? PremiumModels { get; init; }
    /// <summary>Visible models requiring the restricted grant.</summary>
    public Dictionary<string, string[]>? RestrictedModels { get; init; }
    /// <summary>The caller can explicitly save conversations.</summary>
    public bool HistoryEnabled { get; init; }
    /// <summary>Questions reserved for this user today.</summary>
    public int UsedToday { get; init; }
    /// <summary>Whether a shared limit is exhausted. No shared count is exposed.</summary>
    public bool SharedLimitReached { get; init; }
    /// <summary>Current membership for workspace requests, otherwise null.</summary>
    public Guid? MembershipId { get; init; }
    /// <summary>Daily per-user budget.</summary>
    public int UserLimit { get; init; }
}
