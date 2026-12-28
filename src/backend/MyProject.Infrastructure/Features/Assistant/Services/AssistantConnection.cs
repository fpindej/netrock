using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Infrastructure.Features.Assistant.Options;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>Request-scoped connection snapshot bound only after a successful reservation.</summary>
internal sealed class AssistantConnection
{
    /// <summary>Original workspace and policy. A second membership can never resume this stream.</summary>
    internal WorkspaceConnection? Workspace { get; set; }

    /// <summary>Approved connection for this request.</summary>
    internal AssistantOptions? Settings { get; set; }
    /// <summary>Configuration revision watched while the request runs.</summary>
    internal Guid? Revision { get; set; }

    /// <summary>Rechecked on each switch check for personal billing.</summary>
    internal Guid? PersonalKeyRevision { get; set; }

    /// <summary>Public name for attribution.</summary>
    internal string? Provider { get; set; }
}

/// <summary>
/// Nonsecret scope of a workspace reservation, including the approved model. It outlives the provider's
/// consumption of <see cref="AssistantConnection.Settings"/>, so rechecks never need the key.
/// </summary>
internal sealed record WorkspaceConnection(Guid TenantId, Guid MembershipId, Guid PolicyRevision, bool UsesHistory, string Model,
    AssistantFunding Funding, bool OwnerTest);
