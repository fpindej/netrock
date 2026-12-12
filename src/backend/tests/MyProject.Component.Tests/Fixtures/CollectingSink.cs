using Serilog.Core;
using Serilog.Events;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>
/// Serilog sink that records every event for assertions.
/// </summary>
internal sealed class CollectingSink : ILogEventSink
{
    private readonly List<LogEvent> _events = [];

    /// <summary>Gets the captured events in emission order.</summary>
    public IReadOnlyList<LogEvent> Events => _events;

    /// <inheritdoc />
    public void Emit(LogEvent logEvent) => _events.Add(logEvent);
}
