using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MyProject.Api.Tests.Fixtures;
using OpenTelemetry.Logs;

namespace MyProject.Api.Tests.Logging;

/// <summary>
/// Program.cs configures Serilog with <c>writeToProviders: true</c>, which hands every event of the
/// configured logger to each registered <see cref="ILoggerProvider"/>. Serilog writes the console itself,
/// so the only providers left are the OpenTelemetry one, which exports the events, and the test's capturing
/// provider. A default console provider would print each event a second time in its own format.
/// </summary>
public class LoggerProviderTests : IClassFixture<LogCaptureWebApplicationFactory>
{
    private const string ProbeCategory = "LoggerProviderProbe";
    private const string ProbeTemplate = "Logger provider probe {ProbeId}";

    private readonly LogCaptureWebApplicationFactory _factory;

    public LoggerProviderTests(LogCaptureWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public void Host_RegistersOnlyTheOpenTelemetryProviderBesidesTheCapture()
    {
        var providers = _factory.Services.GetServices<ILoggerProvider>().ToList();

        Assert.Equal(2, providers.Count);
        Assert.Single(providers, p => p is OpenTelemetryLoggerProvider);
        Assert.Single(providers, p => ReferenceEquals(p, _factory.Logs));
    }

    [Fact]
    public void ConfiguredLoggerEvent_IsExportedToOpenTelemetryOnce()
    {
        var probeId = Guid.NewGuid();
        var logger = _factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger(ProbeCategory);

        logger.LogInformation(ProbeTemplate, probeId);

        var probeText = probeId.ToString();
        var exported = _factory.ExportedLogs.Records
            .Where(r => r.Message?.Contains(probeText, StringComparison.Ordinal) == true)
            .ToList();
        var exportedRecord = Assert.Single(exported);
        Assert.Equal(ProbeCategory, exportedRecord.Category);

        var captured = _factory.Logs.Events
            .Where(e => e.Template == ProbeTemplate && Equals(e.Properties.GetValueOrDefault("ProbeId"), probeId))
            .ToList();
        Assert.Single(captured);
    }
}
