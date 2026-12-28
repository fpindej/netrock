namespace MyProject.WebApi.Features.Admin.Dtos.AssistantSettings;

/// <summary>Operator-visible connection and daily usage.</summary>
public sealed class AssistantConfigurationResponse
{
    /// <summary>Approved public names and model identifiers.</summary>
    public Dictionary<string, string[]> Providers { get; init; } = [];
    /// <summary>Additional role permissions required for each model.</summary>
    public Dictionary<string, Dictionary<string, string[]>>? ModelGrants { get; init; }
    /// <summary>Connections retaining operator credentials, including inaccessible saved keys.</summary>
    public string[]? KeyProviders { get; init; }
    /// <summary>Selected public name.</summary>
    public string Provider { get; init; } = string.Empty;
    /// <summary>Selected model, even when disabled.</summary>
    public string? SelectedModel { get; init; }
    /// <summary>Whether a usable key exists.</summary>
    public bool HasKey { get; init; }
    /// <summary>Daily user limit.</summary>
    public int UserLimit { get; init; }
    /// <summary>Daily deployment limit.</summary>
    public int DeploymentLimit { get; init; }
    /// <summary>Deployment reservations since midnight UTC.</summary>
    public int UsedToday { get; init; }
    /// <summary>Server request timeout in seconds.</summary>
    public double TimeoutSeconds { get; init; }
    /// <summary>Version required for configuration edits.</summary>
    public Guid Revision { get; init; }

    /// <summary>Whether the operator can explicitly restore the default environment credential.</summary>
    public bool CanRestoreEnvironmentKey { get; init; }

    /// <summary>Whether personal keys are on for users, after server policy.</summary>
    public bool PersonalKeysEnabled { get; init; }

    /// <summary>Server policy permits workspace funding. Discloses no workspace connections.</summary>
    public bool? WorkspaceKeysAllowed { get; init; }
    /// <summary>Whether server policy lets the operator turn personal keys on.</summary>
    public bool CanEnablePersonalKeys { get; init; }
}
