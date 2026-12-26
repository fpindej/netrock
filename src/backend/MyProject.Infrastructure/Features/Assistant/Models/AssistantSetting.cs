namespace MyProject.Infrastructure.Features.Assistant.Models;

/// <summary>
/// The runtime assistant switch, stored as a single row so every API instance reads the same value.
/// A missing row means off.
/// </summary>
internal class AssistantSetting
{
    /// <summary>
    /// The primary key of the only row.
    /// </summary>
    public const int SingletonId = 1;

    /// <summary>
    /// Gets or sets the primary key, always <see cref="SingletonId"/>.
    /// </summary>
    public int Id { get; set; }

    /// <summary>
    /// Gets or sets whether an administrator turned the assistant on.
    /// </summary>
    public bool IsEnabled { get; set; }

    /// <summary>
    /// Gets or sets when the switch last changed (UTC).
    /// </summary>
    public DateTime UpdatedAt { get; set; }

    /// <summary>
    /// Gets or sets the user ID of the administrator who last changed the switch.
    /// </summary>
    public Guid UpdatedBy { get; set; }

    /// <summary>
    /// Gets the concurrency token, mapped to the PostgreSQL <c>xmin</c> system column.
    /// </summary>
    public uint Version { get; private set; }
}
