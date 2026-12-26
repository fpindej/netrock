namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>
/// Sanitizes a provider response once, withholding possible credential echoes across event
/// boundaries. Both streaming and JSON responses must reject the entire answer on a match.
/// </summary>
internal sealed class ProviderAnswerBuffer(string apiKey)
{
    // Match before a token or answer limit can truncate an echo.
    private readonly string _keyPrefix = apiKey[..Math.Min(8, apiKey.Length)];
    private readonly AssistantAnswerSanitizer _text = new();

    internal int Length => _text.Length;

    /// <summary>Send the remaining suffix only after the provider confirms success.</summary>
    internal string Pending { get; private set; } = string.Empty;

    internal bool ContainsKeyPrefix(string value) => value.Contains(_keyPrefix, StringComparison.Ordinal);

    internal bool TryAppend(string fragment, out string delta)
    {
        delta = _text.Append(fragment);
        if (delta.Length == 0)
        {
            return true;
        }

        var candidate = Pending + delta;
        if (ContainsKeyPrefix(candidate))
        {
            delta = string.Empty;
            return false;
        }

        var overlap = Math.Min(candidate.Length, _keyPrefix.Length - 1);
        while (overlap > 0 && !candidate.AsSpan().EndsWith(_keyPrefix.AsSpan(0, overlap), StringComparison.Ordinal))
        {
            overlap--;
        }

        Pending = candidate[^overlap..];
        delta = candidate[..^overlap];
        return true;
    }

    public override string ToString() => _text.ToString();
}
