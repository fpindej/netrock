using MyProject.Infrastructure.Features.Assistant.Options;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>Request-scoped connection snapshot bound only after a successful reservation.</summary>
internal sealed class AssistantConnection
{
    /// <summary>Approved connection for this request.</summary>
    internal AssistantOptions? Settings { get; set; }
    /// <summary>Configuration revision watched while the request runs.</summary>
    internal Guid? Revision { get; set; }

    /// <summary>Rechecked on each switch check for personal billing.</summary>
    internal Guid? PersonalKeyRevision { get; set; }

    /// <summary>Public name for attribution.</summary>
    internal string? Provider { get; set; }
}
