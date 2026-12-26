using System.Text;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>
/// Normalizes untrusted model output before it leaves the API: strips control characters except line
/// breaks and tabs, normalizes line endings, trims and caps the length. Clients still render it as text.
/// </summary>
internal sealed class AssistantAnswerSanitizer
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
        return new AssistantAnswerSanitizer().Append(text);
    }

    private readonly StringBuilder _buffer = new();
    private int _published;

    /// <summary>Holds trailing whitespace until more text arrives. CR is stripped even across frames.</summary>
    internal string Append(string fragment)
    {
        var end = _published;
        foreach (var character in fragment)
        {
            if (_buffer.Length >= MaxAnswerLength)
            {
                break;
            }

            if ((char.IsControl(character) && character is not ('\n' or '\t')) ||
                (_buffer.Length == 0 && char.IsWhiteSpace(character)))
            {
                continue;
            }

            _buffer.Append(character);
            if (!char.IsWhiteSpace(character) && !char.IsHighSurrogate(character))
            {
                end = _buffer.Length;
            }
        }

        var delta = _buffer.ToString(_published, end - _published);
        _published = end;
        return delta;
    }
}
