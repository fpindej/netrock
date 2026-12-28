using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Assistant.Dtos;

/// <summary>
/// Whether the assistant can answer the caller right now.
/// </summary>
public class AssistantStatusResponse
{
    /// <summary>
    /// Whether the assistant is available. When false, clients show no assistant entry point.
    /// </summary>
    public bool IsAvailable { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>
    /// The model that answers when available, for attribution; otherwise null.
    /// </summary>
    public string? Model { [UsedImplicitly] get; [UsedImplicitly] init; }

    /// <summary>Public provider name when available.</summary>
    public string? Provider { [UsedImplicitly] get; [UsedImplicitly] init; }
    /// <summary>Available deployment models after authorization.</summary>
    public Dictionary<string, string[]>? Models { [UsedImplicitly] get; [UsedImplicitly] init; }
    /// <summary>Models allowed with a personal credential.</summary>
    public Dictionary<string, string[]>? PersonalModels { [UsedImplicitly] get; [UsedImplicitly] init; }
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
    public bool HistoryEnabled { [UsedImplicitly] get; [UsedImplicitly] init; }
    /// <summary>Questions reserved for this user today.</summary>
    public int UsedToday { [UsedImplicitly] get; [UsedImplicitly] init; }
    /// <summary>Whether a shared limit is exhausted. No shared count is exposed.</summary>
    public bool SharedLimitReached { get; init; }
    /// <summary>Current membership for workspace requests, otherwise null.</summary>
    public Guid? MembershipId { get; init; }
    /// <summary>Daily per-user budget.</summary>
    public int UserLimit { [UsedImplicitly] get; [UsedImplicitly] init; }
}
