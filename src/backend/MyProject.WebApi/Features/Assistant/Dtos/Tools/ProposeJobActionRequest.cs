using JetBrains.Annotations;
using MyProject.Application.Features.Assistant.Tools.Dtos;

namespace MyProject.WebApi.Features.Assistant.Dtos.Tools;

/// <summary>
/// The change the user explicitly asked the assistant to prepare.
/// </summary>
public class ProposeJobActionRequest
{
    /// <summary>The proposed change: Pause or Resume.</summary>
    public AssistantJobOperation Operation { [UsedImplicitly] get; [UsedImplicitly] init; }
}
