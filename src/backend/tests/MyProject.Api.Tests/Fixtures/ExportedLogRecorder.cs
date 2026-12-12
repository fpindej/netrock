using System.Collections.Concurrent;
using OpenTelemetry;
using OpenTelemetry.Logs;

namespace MyProject.Api.Tests.Fixtures;

/// <summary>
/// OpenTelemetry log processor that records every log record the OpenTelemetry logger provider emits,
/// the same records the OTLP exporter sends to the Aspire dashboard.
/// <para>
/// The SDK pools and reuses <see cref="LogRecord"/> instances, so each record is copied when it ends.
/// </para>
/// </summary>
public sealed class ExportedLogRecorder : BaseProcessor<LogRecord>
{
    private readonly ConcurrentQueue<ExportedLogRecord> _records = new();

    /// <summary>Gets a snapshot of the recorded log records in emission order.</summary>
    public IReadOnlyList<ExportedLogRecord> Records => _records.ToArray();

    /// <inheritdoc />
    public override void OnEnd(LogRecord data) =>
        _records.Enqueue(new ExportedLogRecord(data.CategoryName, data.FormattedMessage));
}

/// <summary>
/// One log record as the OpenTelemetry logger provider emitted it for export.
/// </summary>
/// <param name="Category">The logger category.</param>
/// <param name="Message">The formatted message.</param>
public sealed record ExportedLogRecord(string? Category, string? Message);
