using System.Diagnostics.Metrics;

namespace MyProject.Component.Tests.Fixtures;

/// <summary>
/// An <see cref="IMeterFactory"/> that owns the meters it creates. Each meter is scoped to this factory, so a
/// <c>MetricCollector</c> built from it sees only the measurements of the instances under test, never those of a test
/// class running in parallel. Like the framework's default factory, it returns the same meter for the same name and
/// version, so several metrics instances built from one factory record to the same instruments.
/// </summary>
internal sealed class TestMeterFactory : IMeterFactory
{
    private readonly Dictionary<(string Name, string? Version), Meter> _meters = [];
    private readonly Lock _gate = new();

    /// <inheritdoc />
    public Meter Create(MeterOptions options)
    {
        lock (_gate)
        {
            var key = (options.Name, options.Version);
            if (!_meters.TryGetValue(key, out var meter))
            {
                meter = new Meter(options.Name, options.Version, options.Tags, scope: this);
                _meters[key] = meter;
            }

            return meter;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        lock (_gate)
        {
            foreach (var meter in _meters.Values)
            {
                meter.Dispose();
            }

            _meters.Clear();
        }
    }
}
