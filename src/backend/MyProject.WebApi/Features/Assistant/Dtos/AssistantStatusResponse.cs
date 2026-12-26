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
}
