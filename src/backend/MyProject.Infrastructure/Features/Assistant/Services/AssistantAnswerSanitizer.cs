using System.Text;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>
/// Normalizes untrusted model output before it leaves the API: strips control characters except line
/// breaks and tabs, normalizes line endings, trims and caps the length. Clients still render it as text.
/// </summary>
internal static class AssistantAnswerSanitizer
{
    /// <summary>
    /// The longest answer returned to clients, in characters.
    /// </summary>
    internal const int MaxAnswerLength = 8000;

    /// <summary>
    /// Sanitizes one answer.
    /// </summary>
    /// <param name="text">The raw completion text.</param>
    /// <returns>The sanitized answer, possibly empty.</returns>
    public static string Sanitize(string text)
    {
        var builder = new StringBuilder(Math.Min(text.Length, MaxAnswerLength));

        foreach (var character in text.Replace("\r\n", "\n", StringComparison.Ordinal))
        {
            if (character is '\n' or '\t' || !char.IsControl(character))
            {
                builder.Append(character);
            }
        }

        var sanitized = builder.ToString().Trim();
        return sanitized.Length > MaxAnswerLength ? sanitized[..MaxAnswerLength].TrimEnd() : sanitized;
    }
}
