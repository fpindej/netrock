namespace MyProject.Application.Features.Assistant.Dtos;

/// <summary>
/// A help question as the user sent it.
/// </summary>
/// <param name="Question">The question text.</param>
/// <param name="Locale">The BCP 47 language tag the answer should be written in.</param>
/// <param name="RouteLabel">A short, user-removable name of the page the user is on, or <c>null</c>.</param>
public sealed record AssistantQuestionInput(string Question, string Locale, string? RouteLabel)
{
    /// <summary>Explicit approved connection.</summary>
    public string? Provider { get; init; }
    /// <summary>Exact approved model identifier.</summary>
    public string? Model { get; init; }
    /// <summary>Use only this revision of the caller’s personal key.</summary>
    public Guid? PersonalKeyRevision { get; init; }
    /// <summary>Append to an existing saved chat only when explicitly selected.</summary>
    public Guid? ConversationId { get; init; }
}
