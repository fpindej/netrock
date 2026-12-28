namespace MyProject.Application.Features.Assistant.Dtos;

/// <summary>
/// The assistant switch and the state that decides whether it takes effect.
/// </summary>
/// <param name="IsEnabled">The stored runtime switch; <c>false</c> when it was never set or cannot be read.</param>
/// <param name="Availability">The effective availability for users.</param>
/// <param name="Model">The configured model, or <c>null</c> when none is configured.</param>
/// <param name="UpdatedAt">When the switch last changed (UTC), or <c>null</c> when it was never set.</param>
public sealed record AssistantSettingsOutput(
    bool IsEnabled,
    AssistantAvailability Availability,
    string? Model,
    DateTime? UpdatedAt)
{
    /// <summary>Operator configuration without credentials.</summary>
    public AssistantConfigurationOutput? Configuration { get; init; }
}

/// <summary>Public connection choices and daily deployment usage.</summary>
public sealed record AssistantConfigurationOutput(
    Dictionary<string, string[]> Providers, string Provider, string? SelectedModel,
    bool HasKey, bool CanRestoreEnvironmentKey, int UserLimit, int DeploymentLimit, int UsedToday, double TimeoutSeconds, Guid Revision)
{
    /// <summary>Additional model permissions by provider and exact model identifier.</summary>
    public Dictionary<string, Dictionary<string, string[]>>? ModelGrants { get; init; }
    /// <summary>Connections retaining operator credentials, including inaccessible saved keys.</summary>
    public string[]? KeyProviders { get; init; }
    /// <summary>Whether personal keys are on, after server policy.</summary>
    public bool PersonalKeysEnabled { get; init; }
    /// <summary>Server policy permits workspace funding. Discloses no workspace connections.</summary>
    public bool? WorkspaceKeysAllowed { get; init; }
    /// <summary>Whether server policy lets an operator turn personal keys on.</summary>
    public bool CanEnablePersonalKeys { get; init; }
}
