using MyProject.Application.Features.Assistant.Dtos;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>
/// The one rule that decides whether the assistant is available. The environment wins over the switch.
/// </summary>
internal static class AssistantAvailabilityRules
{
    internal static AssistantAvailability Resolve(bool environmentEnabled, bool configured, bool switchedOn)
    {
        if (!environmentEnabled)
        {
            return AssistantAvailability.DisabledByEnvironment;
        }
        if (!configured)
        {
            return AssistantAvailability.NotConfigured;
        }
        return switchedOn ? AssistantAvailability.Available : AssistantAvailability.TurnedOff;
    }
}
