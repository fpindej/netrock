using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MyProject.Infrastructure.Features.Jobs;
using MyProject.Infrastructure.Features.Jobs.Extensions;
using MyProject.Infrastructure.Tenancy.Extensions;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace MyProject.Component.Tests.Logging;

/// <summary>
/// The recurring job dispatcher tags every event logged in the job's async flow from the job lookup on, by
/// the dispatcher or by the job, with the system actor scope.
/// </summary>
public sealed class JobDispatcherLogEnrichmentTests : IDisposable
{
    // Frozen copies of the log contract (LogPropertyNames.ActorScope, ActorScopes.System). Log queries
    // filter on these strings, so the tests pin the literals instead of reusing the constants.
    private const string ActorScopeProperty = "ActorScope";
    private const string SystemActorScope = "system";

    private const string SucceedingJobId = "succeeding-job";
    private const string FailingJobId = "failing-job";
    private const string UnknownJobId = "unknown-job";
    private const string AfterJobMessage = "Written by the caller after the job";

    private readonly CollectingSink _sink = new();
    private readonly Logger _serilog;
    private readonly ServiceProvider _provider;

    public JobDispatcherLogEnrichmentTests()
    {
        // The application reads Enrich: FromLogContext from appsettings.json; this logger mirrors it.
        _serilog = new LoggerConfiguration()
            .MinimumLevel.Verbose()
            .Enrich.FromLogContext()
            .WriteTo.Sink(_sink)
            .CreateLogger();

        var services = new ServiceCollection()
            .AddLogging(logging => logging.AddSerilog(_serilog))
            .AddTenantContext();
        services.AddScoped<IRecurringJobDefinition>(sp =>
            new LoggingJob(SucceedingJobId, sp.GetRequiredService<ILogger<LoggingJob>>(), failure: null));
        services.AddScoped<IRecurringJobDefinition>(sp =>
            new LoggingJob(FailingJobId, sp.GetRequiredService<ILogger<LoggingJob>>(),
                new InvalidOperationException("The job failed on purpose.")));
        _provider = services.BuildServiceProvider();
    }

    public void Dispose()
    {
        _provider.Dispose();
        _serilog.Dispose();
    }

    [Fact]
    public async Task RunJob_TagsDispatcherAndJobEventsWithSystemScope()
    {
        await ApplicationBuilderExtensions.RunJobAsync(_provider, SucceedingJobId);
        _serilog.Information(AfterJobMessage);

        var jobEvents = _sink.Events.Where(e => e.MessageTemplate.Text != AfterJobMessage).ToList();
        Assert.Contains(jobEvents, e => e.MessageTemplate.Text == LoggingJob.Message);
        Assert.Contains(jobEvents, e => e.MessageTemplate.Text == "Executing job '{JobId}'");
        Assert.Contains(jobEvents, e => e.MessageTemplate.Text == "Job '{JobId}' completed in {ElapsedMs}ms");
        Assert.All(jobEvents, e => Assert.Equal(SystemActorScope, ActorScopeOf(e)));

        // The caller's later events stay untagged. While RunJobAsync is an async method this holds even
        // without disposing the push, because an async method restores the caller's execution context
        // when it returns; the check only guards a refactor to a non-async method, which would leak an
        // undisposed push into the caller.
        var afterJob = Assert.Single(_sink.Events, e => e.MessageTemplate.Text == AfterJobMessage);
        Assert.DoesNotContain(ActorScopeProperty, afterJob.Properties.Keys);
    }

    [Fact]
    public async Task RunJob_FailingJob_TagsTheFailureEventWithSystemScope()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => ApplicationBuilderExtensions.RunJobAsync(_provider, FailingJobId));

        var failure = Assert.Single(_sink.Events, e => e.Level == LogEventLevel.Error);
        Assert.Equal("Job '{JobId}' failed after {ElapsedMs}ms", failure.MessageTemplate.Text);
        Assert.Equal(SystemActorScope, ActorScopeOf(failure));
    }

    [Fact]
    public async Task RunJob_UnknownJob_TagsTheSkipWarningWithSystemScope()
    {
        // Pins the tag ahead of the job lookup: a recurring entry whose definition no longer exists, for
        // example one removed in a later deploy, still fires the dispatcher and lands on this warning.
        await ApplicationBuilderExtensions.RunJobAsync(_provider, UnknownJobId);

        var warning = Assert.Single(_sink.Events, e => e.Level == LogEventLevel.Warning);
        Assert.Equal("No IRecurringJobDefinition found for job '{JobId}' - skipping execution",
            warning.MessageTemplate.Text);
        Assert.Equal(SystemActorScope, ActorScopeOf(warning));
    }

    private static object? ActorScopeOf(LogEvent logEvent) =>
        Assert.IsType<ScalarValue>(Assert.Contains(ActorScopeProperty, logEvent.Properties)).Value;

    /// <summary>
    /// Recurring job that writes one event and then completes or fails.
    /// </summary>
    private sealed class LoggingJob(string jobId, ILogger<LoggingJob> logger, Exception? failure)
        : IRecurringJobDefinition
    {
        public const string Message = "Job body ran";

        public string JobId => jobId;

        public string CronExpression => "0 0 * * *";

        public Task ExecuteAsync()
        {
            logger.LogInformation(Message);
            return failure is null ? Task.CompletedTask : Task.FromException(failure);
        }
    }

    /// <summary>
    /// Serilog sink that records every event for assertions.
    /// </summary>
    private sealed class CollectingSink : ILogEventSink
    {
        private readonly List<LogEvent> _events = [];

        /// <summary>Gets the captured events in emission order.</summary>
        public IReadOnlyList<LogEvent> Events => _events;

        /// <inheritdoc />
        public void Emit(LogEvent logEvent) => _events.Add(logEvent);
    }
}
