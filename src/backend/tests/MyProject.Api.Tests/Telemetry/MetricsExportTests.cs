using System.Collections.Concurrent;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using MyProject.Api.Tests.Fixtures;
using MyProject.Infrastructure.Features.Jobs;
using MyProject.Infrastructure.Features.Jobs.Extensions;
using MyProject.Infrastructure.Telemetry;
using OpenTelemetry;
using OpenTelemetry.Metrics;

namespace MyProject.Api.Tests.Telemetry;

/// <summary>
/// The application's own instruments reach the OpenTelemetry pipeline that ServiceDefaults builds, the one the OTLP
/// exporter sends to the Aspire dashboard. Catches a meter name that drifts between Infrastructure and the
/// <c>AddMeter</c> call, which the component tests (they listen to the meter directly) cannot see.
/// <para>
/// The SDK listens to every meter with the registered name in the process, so a point can also include measurements
/// from another test host running in parallel: the assertions require a point with the exact tags, not an exact count.
/// The instrument names and tag values are frozen copies of the metric contract, which dashboards and alerts query.
/// </para>
/// </summary>
public sealed class MetricsExportTests : IDisposable
{
    private const string FailingJobId = "metrics-export-failing-job";

    private readonly MetricCaptureWebApplicationFactory _factory = new();

    public MetricsExportTests()
    {
        // Starts the host, and with it the OpenTelemetry meter provider
        _factory.CreateClient().Dispose();
    }

    public void Dispose() => _factory.Dispose();

    [Fact]
    public void AuthenticationMetrics_AreExportedWithTheirTags()
    {
        var metrics = _factory.Services.GetRequiredService<AuthenticationMetrics>();

        metrics.LoginFailed(LoginFailureReason.WrongPassword);
        metrics.TwoFactorFailed(TwoFactorMethod.RecoveryCode, TwoFactorFailureReason.WrongCode);
        metrics.LockoutTriggered(LockoutMethod.RecoveryCode);
        metrics.RefreshTokenReuseDetected(RefreshTokenReuseReason.ReissueCapExceeded);

        var exported = _factory.Collect();

        AssertExported(exported, "myproject.auth.login.failures", "{attempt}",
            new Dictionary<string, string> { ["reason"] = "wrong_password" });
        AssertExported(exported, "myproject.auth.two_factor.failures", "{attempt}",
            new Dictionary<string, string> { ["method"] = "recovery_code", ["reason"] = "wrong_code" });
        AssertExported(exported, "myproject.auth.lockouts", "{lockout}",
            new Dictionary<string, string> { ["method"] = "recovery_code" });
        AssertExported(exported, "myproject.auth.refresh_token.reuse_detected", "{detection}",
            new Dictionary<string, string> { ["reason"] = "reissue_cap" });
    }

    [Fact]
    public async Task FailingRecurringJob_IsExportedThroughTheDispatcher()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => ApplicationBuilderExtensions.RunJobAsync(_factory.Services, FailingJobId));

        var exported = _factory.Collect();

        var job = new Dictionary<string, string> { ["job_id"] = FailingJobId };
        AssertExported(exported, "myproject.jobs.executions", "{execution}", job);
        AssertExported(exported, "myproject.jobs.failures", "{execution}", job);
        AssertExported(exported, "myproject.jobs.duration", "s",
            new Dictionary<string, string> { ["job_id"] = FailingJobId, ["outcome"] = "failure" });
    }

    private static void AssertExported(
        IReadOnlyList<ExportedPoint> exported, string name, string unit, Dictionary<string, string> tags)
    {
        var point = Assert.Single(exported, p => p.Name == name
            && p.Tags.Count == tags.Count
            && tags.All(tag => p.Tags.TryGetValue(tag.Key, out var value) && value == tag.Value));
        Assert.Equal(unit, point.Unit);
        Assert.True(point.Count >= 1);
    }

    /// <summary>
    /// One exported metric point: the instrument, its tags, and the counter sum or histogram count.
    /// </summary>
    private sealed record ExportedPoint(string Name, string Unit, IReadOnlyDictionary<string, string> Tags, long Count);

    /// <summary>
    /// API test host with an extra metric reader on the OpenTelemetry meter provider, and a recurring job that fails.
    /// </summary>
    private sealed class MetricCaptureWebApplicationFactory : CustomWebApplicationFactory
    {
        private readonly RecordingExporter _exporter = new();
        private readonly BaseExportingMetricReader _reader;

        public MetricCaptureWebApplicationFactory()
        {
            _reader = new BaseExportingMetricReader(_exporter);
        }

        /// <summary>Collects every metric now and returns the points the reader exported.</summary>
        public IReadOnlyList<ExportedPoint> Collect()
        {
            _exporter.Clear();
            Assert.True(_reader.Collect());
            return _exporter.Points;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);

            builder.ConfigureTestServices(services =>
            {
                services.ConfigureOpenTelemetryMeterProvider(metrics => metrics.AddReader(_reader));
                services.AddScoped<IRecurringJobDefinition, FailingJob>();
            });
        }
    }

    /// <summary>
    /// Copies each exported point of the application's own instruments, because the SDK reuses the batch.
    /// </summary>
    private sealed class RecordingExporter : BaseExporter<Metric>
    {
        private readonly ConcurrentQueue<ExportedPoint> _points = new();

        public IReadOnlyList<ExportedPoint> Points => _points.ToArray();

        public void Clear() => _points.Clear();

        public override ExportResult Export(in Batch<Metric> batch)
        {
            foreach (var metric in batch)
            {
                if (metric.MeterName != "MyProject")
                {
                    continue;
                }

                foreach (ref readonly var point in metric.GetMetricPoints())
                {
                    var tags = new Dictionary<string, string>();
                    foreach (var tag in point.Tags)
                    {
                        tags[tag.Key] = Assert.IsType<string>(tag.Value);
                    }

                    var count = metric.MetricType == MetricType.Histogram
                        ? point.GetHistogramCount()
                        : point.GetSumLong();
                    _points.Enqueue(new ExportedPoint(metric.Name, metric.Unit, tags, count));
                }
            }

            return ExportResult.Success;
        }
    }

    /// <summary>
    /// Recurring job that always fails.
    /// </summary>
    private sealed class FailingJob : IRecurringJobDefinition
    {
        public string JobId => FailingJobId;

        public string CronExpression => "0 0 * * *";

        public Task ExecuteAsync() => throw new InvalidOperationException("The job failed on purpose.");
    }
}
