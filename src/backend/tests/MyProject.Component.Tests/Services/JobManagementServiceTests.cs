using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Hangfire.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Jobs.Dtos;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Jobs;
using MyProject.Infrastructure.Features.Jobs.Models;
using MyProject.Infrastructure.Features.Jobs.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

public class JobManagementServiceTests : IDisposable
{
    private const string OriginalCron = "0 3 * * *";

    private readonly Guid _callerId = Guid.NewGuid();

    // PausedJobCrons is static and shared by every test, so each test works on job ids of its own
    private readonly string _jobId = $"test-job-{Guid.NewGuid():N}";
    private readonly string _otherJobId = $"other-job-{Guid.NewGuid():N}";

    private readonly FailPausedJobSaveInterceptor _failPausedJobSave = new();
    private readonly string _databaseName = Guid.NewGuid().ToString();
    private readonly InMemoryDatabaseRoot _databaseRoot = new();
    private readonly List<MyProjectDbContext> _otherInstanceContexts = [];
    private readonly HashSet<string> _registeredJobIds = [];
    private readonly IJobMutationLock _jobMutationLock = new JobMutationLock(connectionString: null);
    private readonly MyProjectDbContext _dbContext;
    private readonly IRecurringJobManager _jobManager;
    private readonly JobStorage _jobStorage;
    private readonly IStorageConnection _connection;
    private readonly IAuditService _auditService;
    private readonly IRecurringJobDefinition[] _definitions;
    private readonly CapturingLogger<JobManagementService> _logger = new();
    private readonly JobManagementService _sut;

    public JobManagementServiceTests()
    {
        _dbContext = TestDbContextFactory.Create(_databaseName, _databaseRoot, _failPausedJobSave);
        _jobManager = Substitute.For<IRecurringJobManager>();
        _auditService = Substitute.For<IAuditService>();

        // GetRecurringJobs() reads the "recurring-jobs" set, then one hash per id; no job is registered by default
        _connection = Substitute.For<IStorageConnection>();
        _connection.GetAllItemsFromSet("recurring-jobs").Returns(_ => _registeredJobIds.ToHashSet());
        _jobStorage = Substitute.For<JobStorage>();
        _jobStorage.GetConnection().Returns(_connection);

        var definition = Substitute.For<IRecurringJobDefinition>();
        definition.JobId.Returns(_jobId);
        definition.CronExpression.Returns(OriginalCron);
        var otherDefinition = Substitute.For<IRecurringJobDefinition>();
        otherDefinition.JobId.Returns(_otherJobId);
        otherDefinition.CronExpression.Returns(OriginalCron);
        _definitions = [definition, otherDefinition];

        _sut = CreateService(_dbContext);
    }

    public void Dispose()
    {
        JobManagementService.PausedJobCrons.TryRemove(_jobId, out _);
        JobManagementService.PausedJobCrons.TryRemove(_otherJobId, out _);
        foreach (var context in _otherInstanceContexts)
        {
            context.Dispose();
        }

        _dbContext.Dispose();
    }

    /// <summary>
    /// Creates a service on the given context that shares the scheduler, storage, audit service and job lock of
    /// the test, the way every API instance shares Hangfire storage, the database and the advisory lock.
    /// </summary>
    private JobManagementService CreateService(MyProjectDbContext dbContext) =>
        new(
            _logger,
            dbContext,
            _jobManager,
            _jobStorage,
            _definitions,
            _auditService,
            _jobMutationLock,
            new FakeTimeProvider(new DateTimeOffset(2025, 6, 15, 12, 0, 0, TimeSpan.Zero)));

    /// <summary>
    /// Creates a service standing in for an overlapping request (on this or another instance): its own context on
    /// the shared database, since a context is not thread-safe.
    /// </summary>
    private JobManagementService CreateOverlappingService()
    {
        var context = TestDbContextFactory.Create(_databaseName, _databaseRoot);
        _otherInstanceContexts.Add(context);
        return CreateService(context);
    }

    /// <summary>Makes <see cref="_jobId"/> a registered recurring job in the stubbed Hangfire storage.</summary>
    private void RegisterJob(string cron = OriginalCron)
    {
        _registeredJobIds.Add(_jobId);
        _connection.GetAllEntriesFromHash($"recurring-job:{_jobId}")
            .Returns(new Dictionary<string, string> { ["Cron"] = cron });
    }

    /// <summary>
    /// Makes <paramref name="jobId"/> a registered recurring job whose latest run is in the given scheduler state, or
    /// is no longer stored when the state is <c>null</c>.
    /// </summary>
    private void RegisterJobWithRun(
        string jobId, string? state, Dictionary<string, string>? stateData = null, string? retryCount = null)
    {
        var runId = $"run-of-{jobId}";
        _registeredJobIds.Add(jobId);
        _connection.GetAllEntriesFromHash($"recurring-job:{jobId}").Returns(new Dictionary<string, string>
        {
            ["Cron"] = OriginalCron,
            ["LastJobId"] = runId,
            ["LastExecution"] = "2025-06-15T11:00:00.0000000Z"
        });
        _connection.GetStateData(runId).Returns(state is null
            ? null
            : new StateData { Name = state, Reason = "Retry attempt 1 of 10: secret", Data = stateData ?? [] });
        _connection.GetJobParameter(runId, "RetryCount").Returns(retryCount);
    }

    /// <summary>Makes a removal take the job out of the stubbed Hangfire storage, as the real scheduler does.</summary>
    private void ReflectRemovalsInStorage() =>
        _jobManager.When(m => m.RemoveIfExists(Arg.Any<string>()))
            .Do(call => _registeredJobIds.Remove(call.Arg<string>()));

    /// <summary>
    /// Parks the first audit write until the returned gate is released. Every mutation audits while it holds the job
    /// lock, so the first mutation stays inside its critical section and an overlapping one has to wait for it.
    /// Every later write completes at once.
    /// </summary>
    private TaskCompletionSource ParkFirstAudit()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _auditService.LogAsync(
                Arg.Any<string>(),
                userId: Arg.Any<Guid?>(),
                targetEntityType: Arg.Any<string?>(),
                targetEntityId: Arg.Any<Guid?>(),
                metadata: Arg.Any<string?>(),
                ct: Arg.Any<CancellationToken>())
            .Returns(gate.Task, Task.CompletedTask);
        return gate;
    }

    /// <summary>Marks <see cref="_jobId"/> paused, the way <c>PauseJobAsync</c> leaves it.</summary>
    private async Task MarkPausedAsync()
    {
        _dbContext.PausedJobs.Add(new PausedJob
        {
            Id = Guid.NewGuid(),
            JobId = _jobId,
            OriginalCron = OriginalCron,
            PausedAt = new DateTime(2025, 6, 1, 0, 0, 0, DateTimeKind.Utc)
        });
        await _dbContext.SaveChangesAsync();
        JobManagementService.PausedJobCrons[_jobId] = OriginalCron;
    }

    /// <summary>Makes the scheduler throw when the given job is added or updated.</summary>
    private void FailSchedulerUpdate(string jobId) =>
        _jobManager
            .When(m => m.AddOrUpdate(jobId, Arg.Any<Job>(), Arg.Any<string>(), Arg.Any<RecurringJobOptions>()))
            .Do(_ => throw new InvalidOperationException("storage down"));

    /// <summary>
    /// Asserts exactly one audit event: the given action by the caller, no target (job ids are not
    /// Guids, so the job is identified in the metadata) and the platform authority scope. The write
    /// takes no cancellation token, so a client disconnect cannot drop the record of a completed action.
    /// </summary>
    private async Task AssertAuditedByCaller(string action, string expectedMetadata)
    {
        await _auditService.Received(1).LogAsync(
            action,
            userId: _callerId,
            targetEntityType: null,
            targetEntityId: null,
            metadata: expectedMetadata,
            ct: CancellationToken.None);
        Assert.Single(_auditService.ReceivedCalls());
    }

    private Task AssertJobAuditedByCaller(string action) =>
        AssertAuditedByCaller(action, $$"""{"jobId":"{{_jobId}}","authorityScope":"platform"}""");

    private Task AssertNothingAudited() =>
        _auditService.DidNotReceive().LogAsync(
            Arg.Any<string>(),
            userId: Arg.Any<Guid?>(),
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());

    #region Read

    [Fact]
    public async Task GetRecurringJobs_PausedAndActiveJobs_ReportsMatchingCronAndPauseFlag()
    {
        const string activeCron = "0 4 * * *";
        RegisterJob(JobManagementService.NeverCron);
        _registeredJobIds.Add(_otherJobId);
        _connection.GetAllEntriesFromHash($"recurring-job:{_otherJobId}")
            .Returns(new Dictionary<string, string> { ["Cron"] = activeCron });
        JobManagementService.PausedJobCrons[_jobId] = OriginalCron;

        var jobs = await _sut.GetRecurringJobsAsync();

        Assert.Equal(2, jobs.Count);
        var paused = Assert.Single(jobs, j => j.Id == _jobId);
        Assert.True(paused.IsPaused);
        Assert.Equal(OriginalCron, paused.Cron);
        var active = Assert.Single(jobs, j => j.Id == _otherJobId);
        Assert.False(active.IsPaused);
        Assert.Equal(activeCron, active.Cron);
    }

    [Fact]
    public async Task GetRecurringJobDetail_PausedJob_ReturnsOriginalCronAndPaused()
    {
        RegisterJob(JobManagementService.NeverCron);
        JobManagementService.PausedJobCrons[_jobId] = OriginalCron;

        var result = await _sut.GetRecurringJobDetailAsync(_jobId);

        Assert.True(result.IsSuccess);
        Assert.True(result.Value.IsPaused);
        Assert.Equal(OriginalCron, result.Value.Cron);
    }

    [Fact]
    public async Task GetRecurringJobDetail_ActiveJob_ReturnsStoredCronAndNotPaused()
    {
        RegisterJob();

        var result = await _sut.GetRecurringJobDetailAsync(_jobId);

        Assert.True(result.IsSuccess);
        Assert.False(result.Value.IsPaused);
        Assert.Equal(OriginalCron, result.Value.Cron);
    }

    /// <summary>
    /// Every scheduler state a run can be in, with the retry count Hangfire keeps on the run. The count survives the
    /// retries, so it must not turn a finished run back into a failing one.
    /// </summary>
    public static TheoryData<string?, string?, JobRunOutcome> RunStates => new()
    {
        { EnqueuedState.StateName, null, JobRunOutcome.Running },
        { EnqueuedState.StateName, "1", JobRunOutcome.Retrying },
        { ProcessingState.StateName, null, JobRunOutcome.Running },
        { ProcessingState.StateName, "1", JobRunOutcome.Running },
        { ScheduledState.StateName, "1", JobRunOutcome.Retrying },
        { SucceededState.StateName, null, JobRunOutcome.Succeeded },
        { SucceededState.StateName, "10", JobRunOutcome.Succeeded },
        { FailedState.StateName, "10", JobRunOutcome.Failed },
        { DeletedState.StateName, null, JobRunOutcome.Unknown },
        { null, null, JobRunOutcome.Unknown }
    };

    [Theory]
    [MemberData(nameof(RunStates))]
    public async Task GetRecurringJobs_LatestRunInState_ReportsOutcomeAndKeepsLastStatus(
        string? state, string? retryCount, JobRunOutcome expected)
    {
        RegisterJobWithRun(_jobId, state, retryCount: retryCount);

        var job = Assert.Single(await _sut.GetRecurringJobsAsync());

        Assert.Equal(expected, job.LastRunOutcome);
        Assert.Equal(state, job.LastStatus);
        Assert.Null(job.NextRetryAt);
    }

    [Fact]
    public async Task GetRecurringJobs_NeverRunOrPaused_ReportsOutcomeApartFromPause()
    {
        RegisterJob();
        RegisterJobWithRun(_otherJobId, FailedState.StateName, retryCount: "10");
        JobManagementService.PausedJobCrons[_jobId] = OriginalCron;
        JobManagementService.PausedJobCrons[_otherJobId] = OriginalCron;

        var jobs = await _sut.GetRecurringJobsAsync();

        Assert.All(jobs, job => Assert.True(job.IsPaused));
        Assert.Equal(JobRunOutcome.NeverRun, Assert.Single(jobs, j => j.Id == _jobId).LastRunOutcome);
        Assert.Equal(JobRunOutcome.Failed, Assert.Single(jobs, j => j.Id == _otherJobId).LastRunOutcome);
    }

    [Fact]
    public async Task GetRecurringJobs_QueuedRunsBeyondTheLimit_HaveUnknownOutcome()
    {
        for (var i = 0; i <= JobManagementService.MaxRetryLookups; i++)
        {
            RegisterJobWithRun($"{_jobId}-{i}", EnqueuedState.StateName, retryCount: "1");
        }

        var jobs = await _sut.GetRecurringJobsAsync();

        Assert.Equal(JobManagementService.MaxRetryLookups,
            jobs.Count(job => job.LastRunOutcome == JobRunOutcome.Retrying));
        Assert.Single(jobs, job => job.LastRunOutcome == JobRunOutcome.Unknown);
    }

    [Fact]
    public async Task GetRecurringJobs_MoreRetriesThanTheLimit_StopsReadingAndStillReportsThemFailing()
    {
        const int jobCount = JobManagementService.MaxRetryLookups + 5;
        for (var i = 0; i < jobCount; i++)
        {
            RegisterJobWithRun($"{_jobId}-{i}", ScheduledState.StateName,
                new Dictionary<string, string> { ["EnqueueAt"] = "2025-06-15T12:00:30.0000000Z" }, retryCount: "1");
        }

        var jobs = await _sut.GetRecurringJobsAsync();

        // Hangfire itself reads each run's state once to list the jobs; the rest is what the outcome adds
        Assert.Equal(jobCount + JobManagementService.MaxRetryLookups,
            _connection.ReceivedCalls().Count(c => c.GetMethodInfo().Name == nameof(IStorageConnection.GetStateData)));
        _connection.DidNotReceive().GetJobParameter(Arg.Any<string>(), Arg.Any<string>());
        _jobStorage.DidNotReceive().GetMonitoringApi();
        Assert.Equal(jobCount, jobs.Count);
        Assert.All(jobs, job => Assert.Equal(JobRunOutcome.Retrying, job.LastRunOutcome));
        Assert.Equal(JobManagementService.MaxRetryLookups,
            jobs.Count(j => j.NextRetryAt == new DateTimeOffset(2025, 6, 15, 12, 0, 30, TimeSpan.Zero)));
        Assert.Equal(5, jobs.Count(j => j.NextRetryAt is null));
    }

    [Fact]
    public async Task GetRecurringJobs_FinishedRuns_AddNoStorageReads()
    {
        RegisterJobWithRun(_jobId, SucceededState.StateName);
        RegisterJobWithRun(_otherJobId, FailedState.StateName, retryCount: "10");
        _connection.ClearReceivedCalls();

        await _sut.GetRecurringJobsAsync();

        _connection.Received(2).GetStateData(Arg.Any<string>());
        _connection.DidNotReceive().GetJobParameter(Arg.Any<string>(), Arg.Any<string>());
    }

    #endregion

    #region TriggerJob

    [Fact]
    public async Task TriggerJob_RegisteredJob_TriggersAndAuditsCaller()
    {
        RegisterJob();

        var result = await _sut.TriggerJobAsync(_callerId, _jobId);

        Assert.True(result.IsSuccess);
        _jobManager.Received(1).Trigger(_jobId);
        await AssertJobAuditedByCaller(AuditActions.AdminTriggerJob);
    }

    [Fact]
    public async Task TriggerJob_UnknownJob_ReturnsNotFoundAndWritesNoEvent()
    {
        var result = await _sut.TriggerJobAsync(_callerId, _jobId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Jobs.NotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
        _jobManager.DidNotReceive().Trigger(Arg.Any<string>());
        await AssertNothingAudited();
    }

    [Fact]
    public async Task TriggerJob_SchedulerFails_ReturnsTriggerFailedAndWritesNoEvent()
    {
        RegisterJob();
        _jobManager.When(m => m.Trigger(_jobId)).Do(_ => throw new InvalidOperationException("storage down"));

        var result = await _sut.TriggerJobAsync(_callerId, _jobId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Jobs.TriggerFailed, result.Error);
        await AssertNothingAudited();
    }

    #endregion

    #region PauseJob

    [Fact]
    public async Task PauseJob_ActiveJob_PausesAndAuditsCaller()
    {
        RegisterJob();

        var result = await _sut.PauseJobAsync(_callerId, _jobId);

        Assert.True(result.IsSuccess);
        Assert.Equal(OriginalCron, JobManagementService.PausedJobCrons[_jobId]);
        Assert.True(await _dbContext.PausedJobs.AnyAsync(p => p.JobId == _jobId));
        _jobManager.Received(1).AddOrUpdate(
            _jobId, Arg.Any<Job>(), JobManagementService.NeverCron, Arg.Any<RecurringJobOptions>());
        await AssertJobAuditedByCaller(AuditActions.AdminPauseJob);
    }

    [Fact]
    public async Task PauseJob_SchedulerFailsAfterPauseIsPersisted_StillAuditsCaller()
    {
        RegisterJob();
        FailSchedulerUpdate(_jobId);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.PauseJobAsync(_callerId, _jobId));

        // The pause is persisted and applied at the next startup, and a retry is a silent no-op,
        // so this call is the only one that can attribute it
        Assert.Equal("storage down", ex.Message);
        Assert.True(await _dbContext.PausedJobs.AnyAsync(p => p.JobId == _jobId));
        Assert.True(JobManagementService.PausedJobCrons.ContainsKey(_jobId));
        await AssertJobAuditedByCaller(AuditActions.AdminPauseJob);
    }

    [Fact]
    public async Task PauseJob_PauseStateSaveFails_ThrowsAndWritesNoEvent()
    {
        RegisterJob();
        _failPausedJobSave.FailOn = EntityState.Added;

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => _sut.PauseJobAsync(_callerId, _jobId));

        // The pause failed at its first change: the job is neither paused nor rescheduled, so there is nothing
        // to attribute
        Assert.Equal(FailPausedJobSaveInterceptor.Message, ex.Message);
        Assert.False(JobManagementService.PausedJobCrons.ContainsKey(_jobId));
        _jobManager.DidNotReceive().AddOrUpdate(
            Arg.Any<string>(), Arg.Any<Job>(), Arg.Any<string>(), Arg.Any<RecurringJobOptions>());
        await AssertNothingAudited();
    }

    [Fact]
    public async Task PauseJob_UnknownJob_ReturnsNotFoundAndWritesNoEvent()
    {
        var result = await _sut.PauseJobAsync(_callerId, _jobId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Jobs.NotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
        Assert.False(JobManagementService.PausedJobCrons.ContainsKey(_jobId));
        await AssertNothingAudited();
    }

    [Fact]
    public async Task PauseJob_AlreadyPaused_SucceedsWithoutChangeAndWritesNoEvent()
    {
        RegisterJob();
        await MarkPausedAsync();

        var result = await _sut.PauseJobAsync(_callerId, _jobId);

        // A no-op success changes nothing, so there is no action to attribute
        Assert.True(result.IsSuccess);
        Assert.Equal(1, await _dbContext.PausedJobs.CountAsync(p => p.JobId == _jobId));
        _jobManager.DidNotReceive().AddOrUpdate(
            Arg.Any<string>(), Arg.Any<Job>(), Arg.Any<string>(), Arg.Any<RecurringJobOptions>());
        await AssertNothingAudited();
    }

    [Fact]
    public async Task PauseJob_PausedOnAnotherInstance_SucceedsWithoutChangeAndCachesPause()
    {
        // A pause made on another instance is in the database but not in this process's cache: inserting a second
        // pause row would break the unique index on the job id
        RegisterJob();
        await MarkPausedAsync();
        JobManagementService.PausedJobCrons.TryRemove(_jobId, out _);

        var result = await _sut.PauseJobAsync(_callerId, _jobId);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, await _dbContext.PausedJobs.CountAsync(p => p.JobId == _jobId));
        Assert.Equal(OriginalCron, JobManagementService.PausedJobCrons[_jobId]);
        _jobManager.DidNotReceive().AddOrUpdate(
            Arg.Any<string>(), Arg.Any<Job>(), Arg.Any<string>(), Arg.Any<RecurringJobOptions>());
        await AssertNothingAudited();
    }

    #endregion

    #region ResumeJob

    [Fact]
    public async Task ResumeJob_PausedJob_RestoresScheduleAndAuditsCaller()
    {
        RegisterJob();
        await MarkPausedAsync();

        var result = await _sut.ResumeJobAsync(_callerId, _jobId);

        Assert.True(result.IsSuccess);
        Assert.False(JobManagementService.PausedJobCrons.ContainsKey(_jobId));
        Assert.False(await _dbContext.PausedJobs.AnyAsync(p => p.JobId == _jobId));
        _jobManager.Received(1).AddOrUpdate(_jobId, Arg.Any<Job>(), OriginalCron, Arg.Any<RecurringJobOptions>());
        await AssertJobAuditedByCaller(AuditActions.AdminResumeJob);
    }

    [Fact]
    public async Task ResumeJob_ResumedOnAnotherInstance_ClearsStaleCacheAndWritesNoEvent()
    {
        // The pause row is the state every instance shares; the cache is per process. A cached pause without a row
        // is left over from a resume on another instance, which already rescheduled and attributed the job
        RegisterJob();
        JobManagementService.PausedJobCrons[_jobId] = OriginalCron;

        var result = await _sut.ResumeJobAsync(_callerId, _jobId);

        Assert.True(result.IsSuccess);
        Assert.False(JobManagementService.PausedJobCrons.ContainsKey(_jobId));
        _jobManager.DidNotReceive().AddOrUpdate(
            Arg.Any<string>(), Arg.Any<Job>(), Arg.Any<string>(), Arg.Any<RecurringJobOptions>());
        await AssertNothingAudited();
    }

    [Fact]
    public async Task ResumeJob_PausedOnAnotherInstance_RestoresPersistedScheduleAndAuditsCaller()
    {
        // A pause made on another instance is in the database but not in this process's cache
        RegisterJob();
        await MarkPausedAsync();
        JobManagementService.PausedJobCrons.TryRemove(_jobId, out _);

        var result = await _sut.ResumeJobAsync(_callerId, _jobId);

        Assert.True(result.IsSuccess);
        Assert.False(await _dbContext.PausedJobs.AnyAsync(p => p.JobId == _jobId));
        _jobManager.Received(1).AddOrUpdate(_jobId, Arg.Any<Job>(), OriginalCron, Arg.Any<RecurringJobOptions>());
        await AssertJobAuditedByCaller(AuditActions.AdminResumeJob);
    }

    [Fact]
    public async Task ResumeJob_SchedulerFailsAfterPauseStateIsCleared_StillAuditsCaller()
    {
        RegisterJob();
        await MarkPausedAsync();
        FailSchedulerUpdate(_jobId);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.ResumeJobAsync(_callerId, _jobId));

        // The pause state is gone, so the job is back on its schedule from the next startup, and a retry
        // is a silent no-op, so this call is the only one that can attribute the resume
        Assert.Equal("storage down", ex.Message);
        Assert.False(await _dbContext.PausedJobs.AnyAsync(p => p.JobId == _jobId));
        Assert.False(JobManagementService.PausedJobCrons.ContainsKey(_jobId));
        await AssertJobAuditedByCaller(AuditActions.AdminResumeJob);
    }

    [Fact]
    public async Task ResumeJob_PauseStateDeleteFails_ThrowsAndWritesNoEvent()
    {
        RegisterJob();
        await MarkPausedAsync();
        _failPausedJobSave.FailOn = EntityState.Deleted;

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => _sut.ResumeJobAsync(_callerId, _jobId));

        // The resume failed at its first change: the job is still paused and its schedule untouched,
        // so there is nothing to attribute
        Assert.Equal(FailPausedJobSaveInterceptor.Message, ex.Message);
        Assert.True(JobManagementService.PausedJobCrons.ContainsKey(_jobId));
        _jobManager.DidNotReceive().AddOrUpdate(
            Arg.Any<string>(), Arg.Any<Job>(), Arg.Any<string>(), Arg.Any<RecurringJobOptions>());
        await AssertNothingAudited();
    }

    [Fact]
    public async Task ResumeJob_UnknownJob_ReturnsNotFoundAndWritesNoEvent()
    {
        var result = await _sut.ResumeJobAsync(_callerId, _jobId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Jobs.NotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
        await AssertNothingAudited();
    }

    [Fact]
    public async Task ResumeJob_NotPaused_SucceedsWithoutChangeAndWritesNoEvent()
    {
        RegisterJob();

        var result = await _sut.ResumeJobAsync(_callerId, _jobId);

        // A no-op success changes nothing, so there is no action to attribute
        Assert.True(result.IsSuccess);
        _jobManager.DidNotReceive().AddOrUpdate(
            Arg.Any<string>(), Arg.Any<Job>(), Arg.Any<string>(), Arg.Any<RecurringJobOptions>());
        await AssertNothingAudited();
    }

    #endregion

    #region RemoveJob

    [Fact]
    public async Task RemoveJob_PausedJob_RemovesJobAndPauseStateAndAuditsCaller()
    {
        RegisterJob();
        await MarkPausedAsync();

        var result = await _sut.RemoveJobAsync(_callerId, _jobId);

        Assert.True(result.IsSuccess);
        _jobManager.Received(1).RemoveIfExists(_jobId);
        Assert.False(JobManagementService.PausedJobCrons.ContainsKey(_jobId));
        Assert.False(await _dbContext.PausedJobs.AnyAsync(p => p.JobId == _jobId));
        await AssertJobAuditedByCaller(AuditActions.AdminRemoveJob);
    }

    [Fact]
    public async Task RemoveJob_PauseStateCleanupFails_StillAuditsCaller()
    {
        RegisterJob();
        await MarkPausedAsync();
        _failPausedJobSave.FailOn = EntityState.Deleted;

        var ex = await Assert.ThrowsAsync<DbUpdateException>(() => _sut.RemoveJobAsync(_callerId, _jobId));

        // The job is already gone from the scheduler and a retry returns not found,
        // so this call is the only one that can attribute the removal
        Assert.Equal(FailPausedJobSaveInterceptor.Message, ex.Message);
        _jobManager.Received(1).RemoveIfExists(_jobId);
        await AssertJobAuditedByCaller(AuditActions.AdminRemoveJob);
    }

    [Fact]
    public async Task RemoveJob_SchedulerFails_ThrowsAndWritesNoEvent()
    {
        RegisterJob();
        await MarkPausedAsync();
        _jobManager.When(m => m.RemoveIfExists(_jobId)).Do(_ => throw new InvalidOperationException("storage down"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.RemoveJobAsync(_callerId, _jobId));

        // The removal failed at its first change: the job is still scheduled and keeps its pause state,
        // so there is nothing to attribute
        Assert.Equal("storage down", ex.Message);
        Assert.True(await _dbContext.PausedJobs.AnyAsync(p => p.JobId == _jobId));
        Assert.True(JobManagementService.PausedJobCrons.ContainsKey(_jobId));
        await AssertNothingAudited();
    }

    [Fact]
    public async Task RemoveJob_UnknownJob_ReturnsNotFoundAndWritesNoEvent()
    {
        var result = await _sut.RemoveJobAsync(_callerId, _jobId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Jobs.NotFound, result.Error);
        Assert.Equal(ErrorType.NotFound, result.ErrorType);
        _jobManager.DidNotReceive().RemoveIfExists(Arg.Any<string>());
        await AssertNothingAudited();
    }

    #endregion

    #region RestoreJobs

    [Fact]
    public async Task RestoreJobs_ReRegistersEveryDefinitionAndAuditsCallerWithCount()
    {
        var result = await _sut.RestoreJobsAsync(_callerId);

        Assert.True(result.IsSuccess);
        _jobManager.Received(1).AddOrUpdate(_jobId, Arg.Any<Job>(), OriginalCron, Arg.Any<RecurringJobOptions>());
        _jobManager.Received(1).AddOrUpdate(_otherJobId, Arg.Any<Job>(), OriginalCron, Arg.Any<RecurringJobOptions>());
        // The operation reports only how many definitions it re-registered and whether that was all of them, so that
        // is what is recorded, with the platform authority scope
        await AssertAuditedByCaller(AuditActions.AdminRestoreJobs,
            """{"definitionCount":2,"success":true,"authorityScope":"platform"}""");
    }

    [Fact]
    public async Task RestoreJobs_SchedulerFailsPartWay_ReturnsRestoreFailedAndAuditsPartialRestore()
    {
        // Definitions are restored in order, so the first is re-registered before the second throws
        FailSchedulerUpdate(_otherJobId);

        var result = await _sut.RestoreJobsAsync(_callerId);

        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Jobs.RestoreFailed, result.Error);
        _jobManager.Received(1).AddOrUpdate(_jobId, Arg.Any<Job>(), OriginalCron, Arg.Any<RecurringJobOptions>());
        // The re-registered definition stays registered, so the partial restore is attributed with its outcome
        await AssertAuditedByCaller(AuditActions.AdminRestoreJobs,
            """{"definitionCount":1,"success":false,"authorityScope":"platform"}""");
    }

    [Fact]
    public async Task RestoreJobs_SchedulerFailsOnFirstDefinition_ReturnsRestoreFailedAndWritesNoEvent()
    {
        FailSchedulerUpdate(_jobId);

        var result = await _sut.RestoreJobsAsync(_callerId);

        // Nothing was re-registered, so there is no change to attribute
        Assert.True(result.IsFailure);
        Assert.Equal(ErrorMessages.Jobs.RestoreFailed, result.Error);
        _jobManager.DidNotReceive().AddOrUpdate(
            _otherJobId, Arg.Any<Job>(), Arg.Any<string>(), Arg.Any<RecurringJobOptions>());
        await AssertNothingAudited();
    }

    [Fact]
    public async Task RestoreJobs_JobPausedOnAnotherInstance_KeepsItPaused()
    {
        await MarkPausedAsync();
        JobManagementService.PausedJobCrons.TryRemove(_jobId, out _);

        var result = await _sut.RestoreJobsAsync(_callerId);

        Assert.True(result.IsSuccess);
        _jobManager.Received(1).AddOrUpdate(
            _jobId, Arg.Any<Job>(), JobManagementService.NeverCron, Arg.Any<RecurringJobOptions>());
        _jobManager.Received(1).AddOrUpdate(_otherJobId, Arg.Any<Job>(), OriginalCron, Arg.Any<RecurringJobOptions>());
        Assert.Equal(OriginalCron, JobManagementService.PausedJobCrons[_jobId]);
    }

    #endregion

    #region Overlapping mutations

    // Each test parks a first mutation inside its critical section (in its audit write) and starts an overlapping
    // mutation of the same job on a second service, standing in for another request or API instance. Everything
    // the services call completes synchronously, so without the lock the overlapping call would already be done;
    // with it, the call waits until the first mutation has finished and then sees its outcome.

    [Fact]
    public async Task RemoveJob_OverlappingRemove_WaitsAndReturnsNotFound()
    {
        RegisterJob();
        await MarkPausedAsync();
        ReflectRemovalsInStorage();
        var gate = ParkFirstAudit();

        var first = _sut.RemoveJobAsync(_callerId, _jobId);
        var second = CreateOverlappingService().RemoveJobAsync(_callerId, _jobId);

        Assert.False(second.IsCompleted);
        gate.SetResult();

        Assert.True((await first).IsSuccess);
        var secondResult = await second;
        Assert.True(secondResult.IsFailure);
        Assert.Equal(ErrorMessages.Jobs.NotFound, secondResult.Error);
        Assert.Equal(ErrorType.NotFound, secondResult.ErrorType);
        _jobManager.Received(1).RemoveIfExists(_jobId);
        Assert.False(await _dbContext.PausedJobs.AnyAsync(p => p.JobId == _jobId));
        await AssertJobAuditedByCaller(AuditActions.AdminRemoveJob);
    }

    [Fact]
    public async Task ResumeJob_OverlappingRemove_WaitsAndReturnsNotFoundWithoutReschedulingTheJob()
    {
        RegisterJob();
        await MarkPausedAsync();
        ReflectRemovalsInStorage();
        var gate = ParkFirstAudit();

        var remove = _sut.RemoveJobAsync(_callerId, _jobId);
        var resume = CreateOverlappingService().ResumeJobAsync(_callerId, _jobId);

        Assert.False(resume.IsCompleted);
        gate.SetResult();

        Assert.True((await remove).IsSuccess);
        var resumeResult = await resume;
        Assert.True(resumeResult.IsFailure);
        Assert.Equal(ErrorMessages.Jobs.NotFound, resumeResult.Error);
        Assert.Equal(ErrorType.NotFound, resumeResult.ErrorType);
        _jobManager.DidNotReceive().AddOrUpdate(
            Arg.Any<string>(), Arg.Any<Job>(), Arg.Any<string>(), Arg.Any<RecurringJobOptions>());
        await AssertJobAuditedByCaller(AuditActions.AdminRemoveJob);
    }

    [Fact]
    public async Task RemoveJob_OverlappingResume_WaitsAndRemovesTheResumedJob()
    {
        RegisterJob();
        await MarkPausedAsync();
        ReflectRemovalsInStorage();
        var gate = ParkFirstAudit();

        var resume = _sut.ResumeJobAsync(_callerId, _jobId);
        var remove = CreateOverlappingService().RemoveJobAsync(_callerId, _jobId);

        Assert.False(remove.IsCompleted);
        _jobManager.DidNotReceive().RemoveIfExists(Arg.Any<string>());
        gate.SetResult();

        Assert.True((await resume).IsSuccess);
        Assert.True((await remove).IsSuccess);
        Received.InOrder(() =>
        {
            _jobManager.AddOrUpdate(_jobId, Arg.Any<Job>(), OriginalCron, Arg.Any<RecurringJobOptions>());
            _jobManager.RemoveIfExists(_jobId);
        });
        Assert.False(JobManagementService.PausedJobCrons.ContainsKey(_jobId));
    }

    [Fact]
    public async Task PauseJob_OverlappingPause_WaitsAndSucceedsWithoutChange()
    {
        RegisterJob();
        var gate = ParkFirstAudit();

        var first = _sut.PauseJobAsync(_callerId, _jobId);
        var second = CreateOverlappingService().PauseJobAsync(_callerId, _jobId);

        Assert.False(second.IsCompleted);
        gate.SetResult();

        Assert.True((await first).IsSuccess);
        Assert.True((await second).IsSuccess);
        Assert.Equal(1, await _dbContext.PausedJobs.CountAsync(p => p.JobId == _jobId));
        _jobManager.Received(1).AddOrUpdate(
            _jobId, Arg.Any<Job>(), JobManagementService.NeverCron, Arg.Any<RecurringJobOptions>());
        await AssertJobAuditedByCaller(AuditActions.AdminPauseJob);
    }

    [Fact]
    public async Task RestoreJobs_OverlappingRemove_WaitsForTheRemovalBeforeReRegisteringTheJob()
    {
        RegisterJob();
        ReflectRemovalsInStorage();
        var gate = ParkFirstAudit();

        var remove = _sut.RemoveJobAsync(_callerId, _jobId);
        var restore = CreateOverlappingService().RestoreJobsAsync(_callerId);

        Assert.False(restore.IsCompleted);
        _jobManager.DidNotReceive().AddOrUpdate(
            Arg.Any<string>(), Arg.Any<Job>(), Arg.Any<string>(), Arg.Any<RecurringJobOptions>());
        gate.SetResult();

        Assert.True((await remove).IsSuccess);
        Assert.True((await restore).IsSuccess);
        Received.InOrder(() =>
        {
            _jobManager.RemoveIfExists(_jobId);
            _jobManager.AddOrUpdate(_jobId, Arg.Any<Job>(), OriginalCron, Arg.Any<RecurringJobOptions>());
        });
    }

    [Fact]
    public async Task RemoveJob_SchedulerFails_ReleasesTheJobLock()
    {
        RegisterJob();
        _jobManager.When(m => m.RemoveIfExists(_jobId)).Do(_ => throw new InvalidOperationException("storage down"));

        await Assert.ThrowsAsync<InvalidOperationException>(() => _sut.RemoveJobAsync(_callerId, _jobId));

        var pause = await CreateOverlappingService().PauseJobAsync(_callerId, _jobId)
            .WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(pause.IsSuccess);
    }

    #endregion

    #region Logging

    [Theory]
    [InlineData("trigger")]
    [InlineData("remove")]
    [InlineData("pause")]
    [InlineData("resume")]
    public async Task Mutation_UnrecognizedJobId_IsNotWrittenToLogs(string mutation)
    {
        const string forgedId = "job\r\nforged-entry";

        var result = await MutateAsync(mutation, forgedId);

        Assert.Equal(ErrorMessages.Jobs.NotFound, result.Error);
        var entry = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Equal(
            $"Attempted to {mutation} non-existent job '(unknown)'", entry.Message);
        Assert.Equal("(unknown)", LoggedJobId(entry));
    }

    [Theory]
    [InlineData("trigger")]
    [InlineData("remove")]
    [InlineData("pause")]
    [InlineData("resume")]
    public async Task Mutation_DefinedJobNotScheduled_LogsIdFromDefinition(string mutation)
    {
        var result = await MutateAsync(mutation, CopyOf(_jobId));

        Assert.Equal(ErrorMessages.Jobs.NotFound, result.Error);
        Assert.Same(_jobId, LoggedJobId(Assert.Single(_logger.Entries)));
    }

    [Theory]
    [InlineData("trigger", false, LogLevel.Information)]
    [InlineData("remove", false, LogLevel.Warning)]
    [InlineData("pause", false, LogLevel.Information)]
    [InlineData("pause", true, LogLevel.Debug)]
    [InlineData("resume", true, LogLevel.Information)]
    [InlineData("resume", false, LogLevel.Debug)]
    public async Task Mutation_ScheduledJob_LogsIdFromScheduler(string mutation, bool isPaused, LogLevel level)
    {
        RegisterJob();
        if (isPaused)
        {
            await MarkPausedAsync();
        }

        var result = await MutateAsync(mutation, CopyOf(_jobId));

        // Equal text either way, so only the instance shows that the caller's string is not the one logged
        Assert.True(result.IsSuccess);
        var entry = Assert.Single(_logger.Entries);
        Assert.Equal(level, entry.Level);
        Assert.Same(_jobId, LoggedJobId(entry));
    }

    [Fact]
    public async Task TriggerJob_SchedulerFails_LogsIdFromScheduler()
    {
        RegisterJob();
        _jobManager.When(m => m.Trigger(_jobId)).Do(_ => throw new InvalidOperationException("storage down"));

        await _sut.TriggerJobAsync(_callerId, CopyOf(_jobId));

        var entry = Assert.Single(_logger.Entries);
        Assert.Equal(LogLevel.Error, entry.Level);
        Assert.Same(_jobId, LoggedJobId(entry));
    }

    private Task<Result> MutateAsync(string mutation, string jobId) => mutation switch
    {
        "trigger" => _sut.TriggerJobAsync(_callerId, jobId),
        "remove" => _sut.RemoveJobAsync(_callerId, jobId),
        "pause" => _sut.PauseJobAsync(_callerId, jobId),
        "resume" => _sut.ResumeJobAsync(_callerId, jobId),
        _ => throw new ArgumentOutOfRangeException(nameof(mutation), mutation, null)
    };

    /// <summary>Returns an equal but distinct string, standing in for an id bound from a request.</summary>
    private static string CopyOf(string value) => new(value.AsSpan());

    private static object? LoggedJobId(CapturedLogEntry entry) =>
        Assert.Single(entry.Values, v => v.Key == "JobId").Value;

    #endregion

    /// <summary>
    /// Fails every save that holds a <see cref="PausedJob"/> in the <see cref="FailOn"/> state, simulating a database
    /// failure in a pause-state write: the insert of a pause or the delete of one.
    /// </summary>
    private sealed class FailPausedJobSaveInterceptor : SaveChangesInterceptor
    {
        public const string Message = "simulated database failure";

        /// <summary>
        /// Gets or sets the <see cref="PausedJob"/> entry state (<see cref="EntityState.Added"/> or
        /// <see cref="EntityState.Deleted"/>) whose saves fail, or <c>null</c> to let every save through.
        /// </summary>
        public EntityState? FailOn { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var writesFailingState = FailOn is { } state && eventData.Context is { } context
                && context.ChangeTracker.Entries<PausedJob>().Any(e => e.State == state);

            return writesFailingState
                ? throw new DbUpdateException(Message)
                : ValueTask.FromResult(result);
        }
    }
}
