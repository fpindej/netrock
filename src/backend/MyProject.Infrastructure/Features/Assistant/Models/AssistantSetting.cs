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

    /// <summary>Selected provider, or null for the environment default.</summary>
    public string? Provider { get; set; }
    /// <summary>Approved model override.</summary>
    public string? Model { get; set; }
    /// <summary>Credential destination binding. A changed URL requires a fresh key.</summary>
    public string? Destination { get; set; }
    /// <summary>Encrypted key. A bound destination with no key means revoked.</summary>
    public string? EncryptedKey { get; set; }
    /// <summary>Other approved connections, with individually encrypted credentials and explicit revocations.</summary>
    public string? OtherConnections { get; set; }
    /// <summary>UTC daily request budget per user.</summary>
    public int UserLimit { get; set; } = 20;
    /// <summary>UTC daily request budget across the deployment.</summary>
    public int DeploymentLimit { get; set; } = 500;
    /// <summary>
    /// Administrator choice for personal keys, or null to follow the server default. Server policy always wins.
    /// </summary>
    public bool? PersonalKeysEnabled { get; set; }
    /// <summary>Invalidates in-flight requests across changes, including rapid off/on.</summary>
    public Guid Revision { get; set; }

    /// <summary>Changes only when the switch or connection changes.</summary>
    public Guid ConnectionRevision { get; set; }
}
