using System.Diagnostics.Metrics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Jobs;
using MyProject.Infrastructure.Features.Jobs.Extensions;
using MyProject.Infrastructure.Telemetry;
using MyProject.Infrastructure.Tenancy.Extensions;

namespace MyProject.Component.Tests.Telemetry;

/// <summary>
/// The recurring job dispatcher records every execution of a registered job, and the failures and durations, tagged
/// only with the job id and the outcome. An id that no definition matches is never recorded.
/// </summary>
public sealed class JobDispatcherMetricsTests : IDisposable
{
    // Frozen copies of the metric contract: dashboards and alerts query these literals
    private const string MeterName = "MyProject";
    private const string SucceedingJobId = "succeeding-job";
    private const string FailingJobId = "failing-job";

    private readonly TestMeterFactory _meterFactory = new();
    private readonly ServiceProvider _provider;
    private readonly MetricCollector<long> _executions;
    private readonly MetricCollector<long> _failures;
    private readonly MetricCollector<double> _duration;

    public JobDispatcherMetricsTests()
    {
        var services = new ServiceCollection()
            .AddLogging()
            .AddTenantContext()
            .AddSingleton<IMeterFactory>(_meterFactory)
            .AddSingleton<JobMetrics>();
        services.AddScoped<IRecurringJobDefinition>(_ => new StubJob(SucceedingJobId, failure: null));
        services.AddScoped<IRecurringJobDefinition>(_ =>
            new StubJob(FailingJobId, new InvalidOperationException("The job failed on purpose.")));
        _provider = services.BuildServiceProvider();

        _executions = new MetricCollector<long>(_meterFactory, MeterName, "myproject.jobs.executions");
        _failures = new MetricCollector<long>(_meterFactory, MeterName, "myproject.jobs.failures");
        _duration = new MetricCollector<double>(_meterFactory, MeterName, "myproject.jobs.duration");
    }

    public void Dispose()
    {
        _executions.Dispose();
        _failures.Dispose();
        _duration.Dispose();
        _provider.Dispose();
        _meterFactory.Dispose();
    }

    [Fact]
    public async Task RunJob_Succeeds_RecordsExecutionAndSuccessDurationWithoutFailure()
    {
        await ApplicationBuilderExtensions.RunJobAsync(_provider, SucceedingJobId);

        var execution = Assert.Single(_executions.GetMeasurementSnapshot());
        Assert.Equal(1, execution.Value);
        Assert.Equal(SucceedingJobId, Assert.Single(execution.Tags, t => t.Key == "job_id").Value);
        Assert.Single(execution.Tags);

        Assert.Empty(_failures.GetMeasurementSnapshot());

        var duration = Assert.Single(_duration.GetMeasurementSnapshot());
        Assert.True(duration.Value >= 0);
        Assert.Equal(2, duration.Tags.Count);
        Assert.Equal(SucceedingJobId, duration.Tags["job_id"]);
        Assert.Equal("success", duration.Tags["outcome"]);
        Assert.Equal("s", _duration.Instrument?.Unit);
    }

    [Fact]
    public async Task RunJob_Fails_RecordsExecutionFailureAndFailureDuration()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => ApplicationBuilderExtensions.RunJobAsync(_provider, FailingJobId));

        Assert.Equal(FailingJobId, Assert.Single(_executions.GetMeasurementSnapshot()).Tags["job_id"]);

        var failure = Assert.Single(_failures.GetMeasurementSnapshot());
        Assert.Equal(1, failure.Value);
        Assert.Equal(FailingJobId, Assert.Single(failure.Tags, t => t.Key == "job_id").Value);
        Assert.Single(failure.Tags);

        var duration = Assert.Single(_duration.GetMeasurementSnapshot());
        Assert.Equal(FailingJobId, duration.Tags["job_id"]);
        Assert.Equal("failure", duration.Tags["outcome"]);
    }

    [Fact]
    public async Task RunJob_UnknownJob_RecordsNothing()
    {
        // The id comes from Hangfire storage, not from code, so it must never become a tag value
        await ApplicationBuilderExtensions.RunJobAsync(_provider, "removed-job");

        Assert.Empty(_executions.GetMeasurementSnapshot());
        Assert.Empty(_failures.GetMeasurementSnapshot());
        Assert.Empty(_duration.GetMeasurementSnapshot());
    }

    /// <summary>
    /// Recurring job that completes or fails.
    /// </summary>
    private sealed class StubJob(string jobId, Exception? failure) : IRecurringJobDefinition
    {
        public string JobId => jobId;

        public string CronExpression => "0 0 * * *";

        public Task ExecuteAsync() => failure is null ? Task.CompletedTask : Task.FromException(failure);
    }
}
