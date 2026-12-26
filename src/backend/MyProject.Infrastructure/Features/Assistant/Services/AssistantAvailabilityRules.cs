using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Infrastructure.Features.Assistant.Options;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>
/// The one rule that decides whether the assistant is available. The environment wins over the switch.
/// </summary>
internal static class AssistantAvailabilityRules
{
    /// <summary>
    /// Resolves the configuration-only part of the availability, which needs no database read.
    /// </summary>
    /// <param name="options">The server configuration.</param>
    /// <returns>The blocking reason, or <c>null</c> when only the switch remains to check.</returns>
    public static AssistantAvailability? FromConfiguration(AssistantOptions options)
    {
        if (!options.Enabled)
        {
            return AssistantAvailability.DisabledByEnvironment;
        }

        return options.IsConfigured ? null : AssistantAvailability.NotConfigured;
    }

    /// <summary>
    /// Resolves the availability from the configuration and the switch.
    /// </summary>
    /// <param name="options">The server configuration.</param>
    /// <param name="isTurnedOn">The stored switch.</param>
    /// <returns>The effective availability.</returns>
    public static AssistantAvailability Resolve(AssistantOptions options, bool isTurnedOn) =>
        FromConfiguration(options)
        ?? (isTurnedOn ? AssistantAvailability.Available : AssistantAvailability.TurnedOff);
}
