using Microsoft.Extensions.Logging;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>
/// Test logger that records every log entry (rendered message and structured values)
/// so tests can assert on what is - and is not - written to the logs.
/// </summary>
internal sealed class CapturingLogger<T> : ILogger<T>
{
    private readonly List<CapturedLogEntry> _entries = [];

    /// <summary>Gets all captured log entries in the order they were written.</summary>
    public IReadOnlyList<CapturedLogEntry> Entries => _entries;

    /// <inheritdoc />
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    /// <inheritdoc />
    public bool IsEnabled(LogLevel logLevel) => true;

    /// <inheritdoc />
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        var values = state as IEnumerable<KeyValuePair<string, object?>> ?? [];
        _entries.Add(new CapturedLogEntry(logLevel, formatter(state, exception), values.ToList(), exception));
    }
}

/// <summary>
/// A single log entry captured by <see cref="CapturingLogger{T}"/>.
/// </summary>
internal sealed record CapturedLogEntry(
    LogLevel Level,
    string Message,
    IReadOnlyList<KeyValuePair<string, object?>> Values,
    Exception? Exception);
