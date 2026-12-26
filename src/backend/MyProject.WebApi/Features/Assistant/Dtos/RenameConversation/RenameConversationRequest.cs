using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Assistant.Dtos.RenameConversation;

/// <summary>A private conversation title.</summary>
public sealed class RenameConversationRequest
{
    /// <summary>One to one hundred printable characters.</summary>
    public string Title { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;
}
