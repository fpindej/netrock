namespace MyProject.WebApi.Features.Admin.Dtos.AssistantSettings;

/// <summary>Partial operator update. Never log the input or echo the key.</summary>
public sealed class UpdateAssistantConfigurationRequest
{
    /// <summary>Approved provider name.</summary>
    public string? Provider { get; init; }
    /// <summary>Approved model.</summary>
    public string? Model { get; init; }
    /// <summary>Replacement credential.</summary>
    public string? ApiKey { get; init; }
    /// <summary>Remove the named provider credential without changing the default, suppressing environment fallback.</summary>
    public bool Revoke { get; init; }
    /// <summary>Daily user limit.</summary>
    public int? UserLimit { get; init; }
    /// <summary>Daily deployment limit.</summary>
    public int? DeploymentLimit { get; init; }

    /// <summary>Revision of the connection the operator reviewed.</summary>
    public Guid Revision { get; init; }

    /// <summary>Explicitly return to the default environment credential.</summary>
    public bool UseEnvironmentKey { get; init; }

    /// <summary>Turn personal keys on or off for every user, or null to leave them unchanged. Server policy still applies.</summary>
    public bool? PersonalKeysEnabled { get; init; }

    /// <summary>Maps validated operator input without logging the credential.</summary>
    internal Application.Features.Assistant.Dtos.AssistantConfigurationInput ToInput() => new()
    {
        Provider = Provider,
        Model = Model,
        ApiKey = ApiKey,
        Revoke = Revoke,
        UseEnvironmentKey = UseEnvironmentKey,
        PersonalKeysEnabled = PersonalKeysEnabled,
        UserLimit = UserLimit,
        DeploymentLimit = DeploymentLimit,
        Revision = Revision
    };
}
