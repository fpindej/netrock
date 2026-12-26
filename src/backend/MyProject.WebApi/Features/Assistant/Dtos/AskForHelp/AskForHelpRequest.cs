using JetBrains.Annotations;

namespace MyProject.WebApi.Features.Assistant.Dtos.AskForHelp;

/// <summary>
/// A product help question. Carries only what the user chose to send: no account data, page contents or URLs.
/// </summary>
public class AskForHelpRequest
{
    /// <summary>
    /// The question, 1 to 1000 characters.
    /// </summary>
    public string Question { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>
    /// The language to answer in, as a BCP 47 tag such as "en" or "cs".
    /// </summary>
    public string Locale { [UsedImplicitly] get; [UsedImplicitly] init; } = string.Empty;

    /// <summary>
    /// A short, human-readable name of the page the question is about (for example "Settings"), or null. Never a URL.
    /// </summary>
    public string? RouteLabel { [UsedImplicitly] get; [UsedImplicitly] init; }
}
