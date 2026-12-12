using Hangfire;
using Hangfire.Common;
using Hangfire.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Audit;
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
    private readonly ClearCachedPauseInterceptor _clearCachedPause = new();
    private readonly MyProjectDbContext _dbContext;
    private readonly IRecurringJobManager _jobManager;
    private readonly IStorageConnection _connection;
    private readonly IAuditService _auditService;
    private readonly JobManagementService _sut;

    public JobManagementServiceTests()
    {
        _dbContext = TestDbContextFactory.Create(interceptors: [_failPausedJobSave, _clearCachedPause]);
        _jobManager = Substitute.For<IRecurringJobManager>();
        _auditService = Substitute.For<IAuditService>();

        // GetRecurringJobs() reads the "recurring-jobs" set, then one hash per id; no job is registered by default
        _connection = Substitute.For<IStorageConnection>();
        _connection.GetAllItemsFromSet("recurring-jobs").Returns([]);
        var jobStorage = Substitute.For<JobStorage>();
        jobStorage.GetConnection().Returns(_connection);

        var definition = Substitute.For<IRecurringJobDefinition>();
        definition.JobId.Returns(_jobId);
        definition.CronExpression.Returns(OriginalCron);
        var otherDefinition = Substitute.For<IRecurringJobDefinition>();
        otherDefinition.JobId.Returns(_otherJobId);
        otherDefinition.CronExpression.Returns(OriginalCron);

        _sut = new JobManagementService(
            Substitute.For<ILogger<JobManagementService>>(),
            _dbContext,
            _jobManager,
            jobStorage,
            [definition, otherDefinition],
            _auditService,
            new FakeTimeProvider(new DateTimeOffset(2025, 6, 15, 12, 0, 0, TimeSpan.Zero)));
    }

    public void Dispose()
    {
        JobManagementService.PausedJobCrons.TryRemove(_jobId, out _);
        _dbContext.Dispose();
    }

    /// <summary>Makes <see cref="_jobId"/> a registered recurring job in the stubbed Hangfire storage.</summary>
    private void RegisterJob()
    {
        _connection.GetAllItemsFromSet("recurring-jobs").Returns([_jobId]);
        _connection.GetAllEntriesFromHash($"recurring-job:{_jobId}")
            .Returns(new Dictionary<string, string> { ["Cron"] = OriginalCron });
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

        // The pause failed at its first change (on PostgreSQL, a concurrent pause of the same job is rejected
        // by the unique index on the job id): the job is neither paused nor rescheduled, so there is nothing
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
    public async Task ResumeJob_PausedInCacheWithoutPauseRow_RestoresScheduleAndAuditsCaller()
    {
        // The pause row can be gone while the cache still holds the job. In this process, that happens when another
        // resume or a removal of the job deleted the row but has not cleared the cached pause yet: this call is the
        // winning side, so it clears the cached pause, puts the job back on its schedule and is attributed. A resume
        // on another instance deletes the row too, but the cache is per process, so this call records the resume again
        RegisterJob();
        JobManagementService.PausedJobCrons[_jobId] = OriginalCron;

        var result = await _sut.ResumeJobAsync(_callerId, _jobId);

        Assert.True(result.IsSuccess);
        Assert.False(JobManagementService.PausedJobCrons.ContainsKey(_jobId));
        _jobManager.Received(1).AddOrUpdate(_jobId, Arg.Any<Job>(), OriginalCron, Arg.Any<RecurringJobOptions>());
        await AssertJobAuditedByCaller(AuditActions.AdminResumeJob);
    }

    [Fact]
    public async Task ResumeJob_CachedPauseClearedConcurrently_LeavesScheduleAndWritesNoEvent()
    {
        // An overlapping resume or removal of the same job clears the cached pause once this call's delete is written,
        // so that call owns the outcome and its audit event: this call leaves the schedule alone (reapplying it could
        // re-create a removed job) and records nothing
        RegisterJob();
        await MarkPausedAsync();
        _clearCachedPause.JobId = _jobId;

        var result = await _sut.ResumeJobAsync(_callerId, _jobId);

        Assert.True(result.IsSuccess);
        Assert.False(await _dbContext.PausedJobs.AnyAsync(p => p.JobId == _jobId));
        _jobManager.DidNotReceive().AddOrUpdate(
            _jobId, Arg.Any<Job>(), Arg.Any<string>(), Arg.Any<RecurringJobOptions>());
        await AssertNothingAudited();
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

    #endregion

    /// <summary>
    /// Fails every save that holds a <see cref="PausedJob"/> in the <see cref="FailOn"/> state, simulating a database
    /// failure in a pause-state write: the insert of a pause (on PostgreSQL, a concurrent pause of the same job
    /// hits the unique index on the job id) or the delete of one.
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

    /// <summary>
    /// Simulates an overlapping call on <see cref="JobId"/> in this process that clears the cached pause first:
    /// right after a save is written (the pause-row delete of the resume under test), it removes the job from the
    /// pause cache before the resume under test can. It stands in for either a concurrent resume or a concurrent
    /// removal, because both clear the same cache key.
    /// </summary>
    private sealed class ClearCachedPauseInterceptor : SaveChangesInterceptor
    {
        /// <summary>
        /// Gets or sets the job whose cached pause is cleared, or <c>null</c> to simulate no overlap.
        /// </summary>
        public string? JobId { get; set; }

        public override ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (JobId is { } jobId)
            {
                JobManagementService.PausedJobCrons.TryRemove(jobId, out _);
            }

            return ValueTask.FromResult(result);
        }
    }
}
