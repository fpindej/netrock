using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace MyProject.Api.Tests.Fixtures;

/// <summary>
/// Records every log event the application writes, with all of its properties.
/// <para>
/// Program.cs configures Serilog with <c>writeToProviders: true</c>, so Serilog forwards each event,
/// after enrichment, to every registered <see cref="ILoggerProvider"/>. That is the path the
/// OpenTelemetry log exporter reads, so the captured events are exactly what gets exported.
/// </para>
/// </summary>
public sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<CapturedLogEvent> _events = new();

    /// <summary>Gets a snapshot of the captured events in emission order.</summary>
    public IReadOnlyList<CapturedLogEvent> Events => _events.ToArray();

    /// <summary>Discards every captured event.</summary>
    public void Clear() => _events.Clear();

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, _events);

    /// <inheritdoc />
    public void Dispose()
    {
    }

    private sealed class CapturingLogger(string category, ConcurrentQueue<CapturedLogEvent> events) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            // Serilog passes the event's properties as the state, with scalar values unwrapped and
            // structured values as Serilog property values (their ToString renders the content).
            var properties = state as IReadOnlyList<KeyValuePair<string, object?>> ?? [];

            events.Enqueue(new CapturedLogEvent(
                category,
                formatter(state, exception),
                properties.ToDictionary(p => p.Key, p => p.Value),
                exception));
        }
    }
}

/// <summary>
/// One log event as it reached the logger providers.
/// </summary>
/// <param name="Category">The logger category (the Serilog <c>SourceContext</c>).</param>
/// <param name="Message">The rendered message.</param>
/// <param name="Properties">Every property of the event, by name.</param>
/// <param name="Exception">The exception attached to the event, if any.</param>
public sealed record CapturedLogEvent(
    string Category,
    string Message,
    IReadOnlyDictionary<string, object?> Properties,
    Exception? Exception)
{
    /// <summary>Gets the message template the event was written with, or <c>null</c> when it has none.</summary>
    public string? Template => Properties.GetValueOrDefault("{OriginalFormat}") as string;

    /// <summary>
    /// Asserts that the event carries the property <paramref name="name"/> with a value of type
    /// <typeparamref name="T"/>, and returns the value.
    /// </summary>
    /// <typeparam name="T">The expected type of the value.</typeparam>
    /// <param name="name">The property name.</param>
    /// <returns>The property value.</returns>
    public T Property<T>(string name) => Assert.IsType<T>(Assert.Contains(name, Properties));

    /// <summary>
    /// The rendered message and every property value, structured values rendered with their nested
    /// content, for scans that no event carries a value such as an email.
    /// </summary>
    /// <returns>The texts, the rendered message last.</returns>
    public IEnumerable<string> RenderedTexts() =>
        Properties.Values
            .Select(value => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty)
            .Append(Message);
}
