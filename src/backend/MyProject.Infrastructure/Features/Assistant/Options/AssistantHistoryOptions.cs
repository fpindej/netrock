using System.ComponentModel.DataAnnotations;

namespace MyProject.Infrastructure.Features.Assistant.Options;

/// <summary>Saved conversations require an explicit deployment opt-in and user permission.</summary>
public sealed class AssistantHistoryOptions
{
    /// <summary>Whether users may access and save history.</summary>
    public bool Enabled { get; init; }

    /// <summary>Conversations expire this many days after creation or the last completed turn.</summary>
    [Range(1, 365)]
    public int RetentionDays { get; init; } = 30;
}
