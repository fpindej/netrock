namespace MyProject.Application.Features.Assistant.Dtos;

/// <summary>
/// Why the assistant is or is not available, in the order the checks run.
/// </summary>
public enum AssistantAvailability
{
    /// <summary>The environment enables it, a provider is configured and the switch is on.</summary>
    Available = 0,

    /// <summary>The environment configuration disables the assistant; the switch cannot override it.</summary>
    DisabledByEnvironment = 1,

    /// <summary>The environment enables the assistant but the provider key or model is missing.</summary>
    NotConfigured = 2,

    /// <summary>The runtime switch is off, never set, or could not be read.</summary>
    TurnedOff = 3
}
