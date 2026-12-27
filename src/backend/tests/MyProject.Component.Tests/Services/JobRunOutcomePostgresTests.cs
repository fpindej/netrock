using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using Hangfire;
using Hangfire.PostgreSql;
using Hangfire.PostgreSql.Factories;
using Hangfire.States;
using Hangfire.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Jobs.Dtos;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Jobs;
using MyProject.Infrastructure.Features.Jobs.Extensions;
using MyProject.Infrastructure.Features.Jobs.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Telemetry;
using MyProject.Infrastructure.Tenancy.Extensions;
using Npgsql;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Runs a recurring job through the real dispatcher, Hangfire server, retry filter and PostgreSQL storage, because the
/// outcome depends on what Hangfire stores for a failed attempt, which a stubbed storage would only assume.
/// </summary>
public sealed class JobRunOutcomePostgresTests : IAsyncLifetime
{
    private static readonly ConcurrentDictionary<string, IServiceProvider> Dispatchers = new();

    // Unique per test: tests run in parallel on one database server and share the static dictionary above
    private readonly string _jobId = $"outcome-job-{Guid.NewGuid():N}";
    private readonly string _schema = $"hangfire_test_{Guid.NewGuid():N}";
    private readonly TestMeterFactory _meterFactory = new();
    private readonly MyProjectDbContext _dbContext = TestDbContextFactory.Create();
    private readonly SwitchableJob _job;
    private readonly SwitchableJob _other = new($"other-{Guid.NewGuid():N}");
    private readonly ServiceProvider _provider;
    private PostgreSqlStorage? _storage;

    public JobRunOutcomePostgresTests()
    {
        _job = new SwitchableJob(_jobId);
        _provider = new ServiceCollection()
            .AddLogging()
            .AddTenantContext()
            .AddSingleton<IMeterFactory>(_meterFactory)
            .AddSingleton<JobMetrics>()
            .AddScoped<IRecurringJobDefinition>(_ => _job)
            .AddScoped<IRecurringJobDefinition>(_ => _other)
            .BuildServiceProvider();
        Dispatchers[_other.JobId] = _provider;
        Dispatchers[_jobId] = _provider;
    }

    private JobStorage Storage => _storage ??= CreateStorage();

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        Dispatchers.TryRemove(_jobId, out _);
        Dispatchers.TryRemove(_other.JobId, out _);
        await _provider.DisposeAsync();
        await _dbContext.DisposeAsync();
        _meterFactory.Dispose();

        // Null in a skipped test, which has no database
        if (_storage is not null)
        {
            await using var connection = new NpgsqlConnection(PostgresFactAttribute.ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"DROP SCHEMA IF EXISTS \"{_schema}\" CASCADE", connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    [PostgresFact]
    public async Task ThrowingJob_RetryPending_IsRetryingUntilTheRetrySucceeds()
    {
        RegisterJob();
        await AssertOutcomeAsync(JobRunOutcome.NeverRun, lastStatus: null);

        _job.Fails = true;
        TriggerRun();
        await AssertOutcomeAsync(JobRunOutcome.Running, lastStatus: "Enqueued");

        await WorkUntilAsync(ScheduledState.StateName);
        var failing = await AssertOutcomeAsync(JobRunOutcome.Retrying, lastStatus: "Scheduled");
        Assert.True(failing.NextRetryAt > failing.LastExecution);

        // The retry is due and waits for a worker: the last attempt is still a failed one
        EnqueueRetry();
        var queued = await AssertOutcomeAsync(JobRunOutcome.Retrying, lastStatus: "Enqueued");
        Assert.Null(queued.NextRetryAt);

        _job.Fails = false;
        await WorkUntilAsync(SucceededState.StateName);
        await AssertOutcomeAsync(JobRunOutcome.Succeeded, lastStatus: "Succeeded");
        Assert.Equal(2, _job.Attempts);
    }

    [PostgresFact]
    public async Task ThrowingJob_NewRunSucceeds_ClearsTheFailure()
    {
        RegisterJob();
        _job.Fails = true;
        TriggerRun();
        await WorkUntilAsync(ScheduledState.StateName);
        await AssertOutcomeAsync(JobRunOutcome.Retrying, lastStatus: "Scheduled");

        _job.Fails = false;
        TriggerRun();
        await WorkUntilAsync(SucceededState.StateName);

        await AssertOutcomeAsync(JobRunOutcome.Succeeded, lastStatus: "Succeeded");
    }

    [PostgresFact]
    public async Task ThrowingJob_RetriesExhausted_IsFailed()
    {
        RegisterJob();
        _job.Fails = true;
        TriggerRun();
        await WorkUntilAsync(ScheduledState.StateName);

        // Skips the hours between the retries: the next failure is the one after the last allowed retry
        using (var connection = Storage.GetConnection())
        {
            connection.SetJobParameter(ReadJob().LastJobId, "RetryCount",
                AutomaticRetryAttribute.DefaultRetryAttempts.ToString(CultureInfo.InvariantCulture));
        }

        EnqueueRetry();
        await WorkUntilAsync(FailedState.StateName);

        await AssertOutcomeAsync(JobRunOutcome.Failed, lastStatus: "Failed");
    }

    [PostgresFact]
    public async Task History_SharedDispatcher_ExcludesOtherJobsSuccessesAndFailures()
    {
        RegisterJob();
        TriggerRun();
        await WorkUntilAsync(SucceededState.StateName);
        var expected = ReadJob().LastJobId;

        var manager = new RecurringJobManager(Storage);
        var otherId = _other.JobId;
        manager.AddOrUpdate(otherId, () => DispatchAsync(otherId), JobManagementService.NeverCron);
        manager.Trigger(otherId);
        await WorkUntilAsync(SucceededState.StateName, otherId);

        _other.Fails = true;
        manager.Trigger(otherId);
        using (var connection = Storage.GetConnection())
        {
            connection.SetJobParameter(ReadJob(otherId).LastJobId, "RetryCount",
                AutomaticRetryAttribute.DefaultRetryAttempts.ToString(CultureInfo.InvariantCulture));
        }

        await WorkUntilAsync(FailedState.StateName, otherId);
        var detail = await CreateService().GetRecurringJobDetailAsync(_jobId);
        Assert.True(detail.IsSuccess);
        Assert.Equal(expected, Assert.Single(detail.Value.ExecutionHistory).JobId);
        var other = await CreateService().GetRecurringJobDetailAsync(otherId);
        Assert.True(other.IsSuccess);
        Assert.Equal(["Failed", "Succeeded"], other.Value.ExecutionHistory.Select(entry => entry.Status));
    }

    /// <summary>
    /// Stands in for <see cref="ApplicationBuilderExtensions.ExecuteJobAsync"/>, whose service provider is set once per
    /// process at startup. Public and static because Hangfire stores and invokes the method by name.
    /// </summary>
    public static Task DispatchAsync(string jobId) =>
        ApplicationBuilderExtensions.RunJobAsync(Dispatchers[jobId], jobId);

    private PostgreSqlStorage CreateStorage()
    {
        var options = new PostgreSqlStorageOptions
        {
            SchemaName = _schema,
            QueuePollInterval = TimeSpan.FromMilliseconds(50)
        };
        return new PostgreSqlStorage(
            new NpgsqlConnectionFactory(PostgresFactAttribute.ConnectionString!, options), options);
    }

    private void RegisterJob() =>
        new RecurringJobManager(Storage).AddOrUpdate(
            _jobId, () => DispatchAsync(_jobId), JobManagementService.NeverCron);

    private void TriggerRun() => new RecurringJobManager(Storage).Trigger(_jobId);

    private void EnqueueRetry() => Assert.True(new BackgroundJobClient(Storage).Requeue(ReadJob().LastJobId));

    private RecurringJobDto ReadJob(string? id = null)
    {
        using var connection = Storage.GetConnection();
        return Assert.Single(connection.GetRecurringJobs(), job => job.Id == (id ?? _jobId));
    }

    /// <summary>
    /// Runs a Hangfire server only until the latest run reaches <paramref name="state"/>, so no retry starts while a
    /// test asserts (the default retry delay is at least 15 seconds).
    /// </summary>
    private async Task WorkUntilAsync(string state, string? id = null)
    {
        using var server = new BackgroundJobServer(new BackgroundJobServerOptions { WorkerCount = 1 }, Storage);
        var waited = Stopwatch.StartNew();
        while (ReadJob(id).LastJobState != state)
        {
            Assert.True(waited.Elapsed < TimeSpan.FromSeconds(30), $"The run never reached '{state}'.");
            await Task.Delay(TimeSpan.FromMilliseconds(50));
        }
    }

    private JobManagementService CreateService() =>
        new(
            NullLogger<JobManagementService>.Instance,
            _dbContext,
            new RecurringJobManager(Storage),
            Storage,
            [_job],
            Substitute.For<IAuditService>(),
            new JobMutationLock(connectionString: null),
            TimeProvider.System);

    /// <summary>Asserts that the list and the detail report the same outcome next to the unchanged status.</summary>
    private async Task<RecurringJobOutput> AssertOutcomeAsync(JobRunOutcome expected, string? lastStatus)
    {
        var sut = CreateService();
        var listed = Assert.Single(await sut.GetRecurringJobsAsync());
        var detail = await sut.GetRecurringJobDetailAsync(_jobId);

        Assert.Equal(expected, listed.LastRunOutcome);
        Assert.Equal(lastStatus, listed.LastStatus);
        Assert.True(detail.IsSuccess);
        Assert.Equal(expected, detail.Value.LastRunOutcome);
        Assert.Equal(lastStatus, detail.Value.LastStatus);
        Assert.Equal(listed.NextRetryAt, detail.Value.NextRetryAt);
        return listed;
    }

    /// <summary>
    /// Recurring job that throws while <see cref="Fails"/> is set and counts its attempts.
    /// </summary>
    private sealed class SwitchableJob(string jobId) : IRecurringJobDefinition
    {
        public string JobId => jobId;

        public string CronExpression => JobManagementService.NeverCron;

        public bool Fails { get; set; }

        public int Attempts { get; private set; }

        public Task ExecuteAsync()
        {
            Attempts++;
            return Fails
                ? Task.FromException(new InvalidOperationException("The job failed on purpose."))
                : Task.CompletedTask;
        }
    }
}
