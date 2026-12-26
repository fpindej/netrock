namespace MyProject.Application.Features.Assistant.Dtos;

/// <summary>
/// A help question as the user sent it.
/// </summary>
/// <param name="Question">The question text.</param>
/// <param name="Locale">The BCP 47 language tag the answer should be written in.</param>
/// <param name="RouteLabel">A short, user-removable name of the page the user is on, or <c>null</c>.</param>
public sealed record AssistantQuestionInput(string Question, string Locale, string? RouteLabel);
