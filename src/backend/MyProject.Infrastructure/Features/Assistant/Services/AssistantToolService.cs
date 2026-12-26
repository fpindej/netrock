using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Tools;
using MyProject.Application.Features.Assistant.Tools.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Jobs;
using MyProject.Application.Features.Jobs.Dtos;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Infrastructure.Features.Assistant.Services;

/// <summary>
/// Runs user-triggered assistant tools over <see cref="IJobManagementService"/>, which keeps its own locking,
/// idempotency and job audit. Never contacts the provider, reserves quota or logs tool output.
/// <para>
/// Every call passes the same gate: the environment opt-in, the trusted single-tenant scope, a server-resolved
/// user, the caller's permissions (rechecked here, not only by the endpoint attributes) and an available assistant
/// whose stored switch is on. Actions also bind the switch's connection revision, so turning the assistant off
/// or changing its connection invalidates every outstanding approval.
/// </para>
/// <para>
/// An approval is consumed by deleting its row before the action runs. The delete succeeds for exactly one
/// request (a concurrent or replayed confirmation affects no row), and an approval is never reusable, even when
/// the action then fails.
/// </para>
/// <para>
/// The job service is registered only while job scheduling is enabled. Without it every tool reports the assistant
/// as not available instead of failing to resolve.
/// </para>
/// </summary>
internal sealed class AssistantToolService(
    MyProjectDbContext dbContext,
    IOptions<AssistantOptions> options,
    IAssistantSettingsService settingsService,
    IEnumerable<IJobManagementService> jobServices,
    IUserContext userContext,
    ITenantContext tenantContext,
    IRoleAuthorityResolver roleAuthorityResolver,
    IAuditService auditService,
    TimeProvider timeProvider,
    ILogger<AssistantToolService> logger) : IAssistantToolService
{
    /// <summary>How long a proposal can be confirmed.</summary>
    internal static readonly TimeSpan ApprovalLifetime = TimeSpan.FromMinutes(5);

    private static readonly string[] ReadPermissions =
        [AppPermissions.Assistant.Use, AppPermissions.Assistant.Tools, AppPermissions.Jobs.View];

    private static readonly string[] ActionPermissions =
        [.. ReadPermissions, AppPermissions.Assistant.Actions, AppPermissions.Jobs.Manage];

    private readonly IJobManagementService? _jobService = jobServices.FirstOrDefault();

    private readonly record struct Gate(Guid UserId, TenantScope Scope, Guid ConnectionRevision, IJobManagementService Jobs);

    /// <inheritdoc />
    public async Task<Result<AssistantJobListOutput>> ListJobsAsync(CancellationToken cancellationToken)
    {
        var gate = await OpenAsync(action: false, cancellationToken);
        if (!gate.IsSuccess)
        {
            return Result<AssistantJobListOutput>.Failure(gate.Error!, gate.ErrorType!.Value);
        }

        var jobs = await gate.Value.Jobs.GetRecurringJobsAsync();
        var projected = jobs
            .OrderBy(job => job.Id, StringComparer.Ordinal)
            .Take(AssistantJobListOutput.MaxJobs)
            .Select(Project)
            .ToList();

        return Result<AssistantJobListOutput>.Success(
            new AssistantJobListOutput(projected, jobs.Count > AssistantJobListOutput.MaxJobs));
    }

    /// <inheritdoc />
    public async Task<Result<AssistantJobDetailOutput>> GetJobAsync(string jobId, CancellationToken cancellationToken)
    {
        var gate = await OpenAsync(action: false, cancellationToken);
        if (!gate.IsSuccess)
        {
            return Result<AssistantJobDetailOutput>.Failure(gate.Error!, gate.ErrorType!.Value);
        }

        var detail = await gate.Value.Jobs.GetRecurringJobDetailAsync(jobId);
        if (!detail.IsSuccess)
        {
            return Result<AssistantJobDetailOutput>.Failure(detail.Error!, detail.ErrorType ?? ErrorType.NotFound);
        }

        var job = detail.Value;
        // Only the status, time and duration of each run: the exception message and the background job id stay out.
        var runs = job.ExecutionHistory
            .OrderByDescending(run => run.StartedAt)
            .Take(AssistantJobDetailOutput.MaxRuns)
            .Select(run => new AssistantJobRunOutput(run.Status, run.StartedAt, run.Duration))
            .ToList();

        return Result<AssistantJobDetailOutput>.Success(new AssistantJobDetailOutput(
            new AssistantJobOutput(job.Id, job.Cron, job.IsPaused, job.NextExecution, job.LastExecution,
                job.LastRunOutcome, job.NextRetryAt),
            runs));
    }

    /// <inheritdoc />
    public async Task<Result<AssistantActionProposalOutput>> ProposeJobActionAsync(
        string jobId, AssistantJobOperation operation, CancellationToken cancellationToken)
    {
        var gate = await OpenAsync(action: true, cancellationToken);
        if (!gate.IsSuccess)
        {
            return Result<AssistantActionProposalOutput>.Failure(gate.Error!, gate.ErrorType!.Value);
        }

        var detail = await gate.Value.Jobs.GetRecurringJobDetailAsync(jobId);
        if (!detail.IsSuccess)
        {
            return Result<AssistantActionProposalOutput>.Failure(detail.Error!, detail.ErrorType ?? ErrorType.NotFound);
        }

        var isPaused = detail.Value.IsPaused;
        if (isPaused == (operation == AssistantJobOperation.Pause))
        {
            return Result<AssistantActionProposalOutput>.Failure(ErrorMessages.Assistant.ActionStale, ErrorType.Conflict);
        }

        var (userId, scope, revision, _) = gate.Value;
        var now = timeProvider.GetUtcNow();
        var nowUtc = now.UtcDateTime;

        // One outstanding proposal per user.
        var replaced = await dbContext.Set<AssistantActionApproval>()
            .Where(x => x.UserId == userId)
            .ToListAsync(cancellationToken);
        dbContext.RemoveRange(replaced);

        var token = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var expiresAt = now.Add(ApprovalLifetime);
        dbContext.Add(new AssistantActionApproval
        {
            Id = Guid.NewGuid(),
            TokenHash = Hash(token),
            UserId = userId,
            ScopeKind = scope.Kind,
            TenantId = scope.TenantId,
            Operation = operation,
            JobId = detail.Value.Id,
            WasPaused = isPaused,
            ConnectionRevision = revision,
            CreatedAt = nowUtc,
            ExpiresAt = expiresAt.UtcDateTime
        });

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex is DbUpdateConcurrencyException
            or { InnerException: Npgsql.PostgresException { SqlState: Npgsql.PostgresErrorCodes.UniqueViolation } })
        {
            // A concurrent proposal or confirmation removed a row first. Ask the user to retry.
            dbContext.ChangeTracker.Clear();
            logger.LogInformation("Assistant action proposal lost a concurrent write");
            return Result<AssistantActionProposalOutput>.Failure(ErrorMessages.Assistant.ActionStale, ErrorType.Conflict);
        }

        await PurgeExpiredAsync(nowUtc);
        await AuditAsync(AuditActions.AssistantProposeAction, userId, operation, detail.Value.Id, "proposed");
        return Result<AssistantActionProposalOutput>.Success(
            new AssistantActionProposalOutput(token, operation, detail.Value.Id, isPaused, expiresAt));
    }

    /// <inheritdoc />
    public async Task<Result<AssistantActionResultOutput>> ConfirmJobActionAsync(
        AssistantActionConfirmInput input, CancellationToken cancellationToken)
    {
        var gate = await OpenAsync(action: true, cancellationToken);
        if (!gate.IsSuccess)
        {
            return Result<AssistantActionResultOutput>.Failure(gate.Error!, gate.ErrorType!.Value);
        }

        var (userId, scope, revision, jobs) = gate.Value;
        var hash = Hash(input.ApprovalToken);
        var approval = await dbContext.Set<AssistantActionApproval>()
            .FirstOrDefaultAsync(x => x.TokenHash == hash && x.UserId == userId, cancellationToken);

        if (approval is null)
        {
            await AuditAsync(AuditActions.AssistantConfirmAction, userId, input.Operation, null, "rejected");
            return Invalid();
        }

        // Burn the approval before anything else: whatever follows, it can never be used again.
        dbContext.Remove(approval);
        try
        {
            await dbContext.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            dbContext.ChangeTracker.Clear();
            logger.LogInformation("Assistant action approval was already consumed");
            await AuditAsync(AuditActions.AssistantConfirmAction, userId, approval.Operation, approval.JobId, "rejected");
            return Invalid();
        }

        var matches = approval.ScopeKind == scope.Kind
            && approval.TenantId == scope.TenantId
            && approval.Operation == input.Operation
            && string.Equals(approval.JobId, input.JobId, StringComparison.Ordinal)
            && approval.ConnectionRevision == revision
            && approval.ExpiresAt > timeProvider.GetUtcNow().UtcDateTime;
        if (!matches)
        {
            await AuditAsync(AuditActions.AssistantConfirmAction, userId, approval.Operation, approval.JobId, "rejected");
            return Invalid();
        }

        var current = await jobs.GetRecurringJobDetailAsync(approval.JobId);
        if (!current.IsSuccess)
        {
            await AuditAsync(AuditActions.AssistantConfirmAction, userId, approval.Operation, approval.JobId, "not_found");
            return Result<AssistantActionResultOutput>.Failure(current.Error!, current.ErrorType ?? ErrorType.NotFound);
        }

        if (current.Value.IsPaused != approval.WasPaused)
        {
            await AuditAsync(AuditActions.AssistantConfirmAction, userId, approval.Operation, approval.JobId, "stale");
            return Result<AssistantActionResultOutput>.Failure(ErrorMessages.Assistant.ActionStale, ErrorType.Conflict);
        }

        // Job inspection can block on storage. Revalidate after it and immediately before dispatch.
        var latest = await OpenAsync(action: true, cancellationToken);
        if (!latest.IsSuccess || latest.Value.ConnectionRevision != approval.ConnectionRevision
            || latest.Value.UserId != userId || latest.Value.Scope != scope
            || approval.ExpiresAt <= timeProvider.GetUtcNow().UtcDateTime)
        {
            await AuditAsync(AuditActions.AssistantConfirmAction, userId, approval.Operation, approval.JobId, "rejected");
            return Invalid();
        }

        var result = approval.Operation == AssistantJobOperation.Pause
            ? await jobs.PauseJobAsync(userId, approval.JobId)
            : await jobs.ResumeJobAsync(userId, approval.JobId);
        if (!result.IsSuccess)
        {
            await AuditAsync(AuditActions.AssistantConfirmAction, userId, approval.Operation, approval.JobId, "failed");
            return Result<AssistantActionResultOutput>.Failure(result.Error!, result.ErrorType ?? ErrorType.Validation);
        }

        await AuditAsync(AuditActions.AssistantConfirmAction, userId, approval.Operation, approval.JobId, "executed");

        var after = await jobs.GetRecurringJobDetailAsync(approval.JobId);
        var isPaused = after.IsSuccess ? after.Value.IsPaused : approval.Operation == AssistantJobOperation.Pause;
        return Result<AssistantActionResultOutput>.Success(
            new AssistantActionResultOutput(approval.Operation, approval.JobId, isPaused));
    }

    /// <inheritdoc />
    public async Task<Result> CancelJobActionAsync(string approvalToken, CancellationToken cancellationToken)
    {
        // Cancelling only removes the caller's own approval, so it needs no switch or environment check:
        // a user can always withdraw a proposal, even after the assistant was turned off.
        if (tenantContext.Current.Kind != TenantScopeKind.SingleTenant || userContext.UserId is not Guid userId || userId == Guid.Empty)
        {
            return Result.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound);
        }

        var hash = Hash(approvalToken);
        var approval = await dbContext.Set<AssistantActionApproval>()
            .FirstOrDefaultAsync(x => x.TokenHash == hash && x.UserId == userId, cancellationToken);
        if (approval is null)
        {
            return Result.Success();
        }

        dbContext.Remove(approval);
        try
        {
            await dbContext.SaveChangesAsync(CancellationToken.None);
        }
        catch (DbUpdateConcurrencyException)
        {
            // Already confirmed, cancelled or replaced.
            dbContext.ChangeTracker.Clear();
        }

        return Result.Success();
    }

    /// <summary>
    /// Drops expired approvals of every user in a separate, best-effort save, so another user's concurrent
    /// proposal or confirmation never fails this one.
    /// </summary>
    private async Task PurgeExpiredAsync(DateTime nowUtc)
    {
        try
        {
            var expired = await dbContext.Set<AssistantActionApproval>()
                .Where(x => x.ExpiresAt <= nowUtc)
                .Take(100)
                .ToListAsync(CancellationToken.None);
            if (expired.Count > 0)
            {
                dbContext.RemoveRange(expired);
                await dbContext.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (DbUpdateConcurrencyException)
        {
            // Another request removed some of them first.
            dbContext.ChangeTracker.Clear();
        }
        catch (Exception ex) when (ex is DbUpdateException or DbException)
        {
            // The proposal is committed. Never retry failed deletions in the subsequent audit save.
            dbContext.ChangeTracker.Clear();
            logger.LogWarning("Failed to purge expired assistant approvals ({ErrorType})", ex.GetType().Name);
        }
    }

    /// <summary>
    /// Checks every precondition a tool call shares, in order: environment opt-in, scope and user, permissions,
    /// then the stored switch and the assistant's availability. Fails closed when the switch cannot be read.
    /// </summary>
    private async Task<Result<Gate>> OpenAsync(bool action, CancellationToken cancellationToken)
    {
        var settings = options.Value;
        var scope = tenantContext.Current;
        if (!settings.Enabled || !settings.AllowTools || (action && !settings.AllowActions)
            || _jobService is not { } jobs || scope.Kind != TenantScopeKind.SingleTenant
            || userContext.UserId is not Guid userId || userId == Guid.Empty)
        {
            return Result<Gate>.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound);
        }

        var required = action ? ActionPermissions : ReadPermissions;
        if (!required.All(userContext.HasPermission))
        {
            return Result<Gate>.Failure(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden);
        }

        AssistantSetting? setting;
        try
        {
            // A valid access token can outlive a role change, including between proposal and confirmation.
            var authority = await roleAuthorityResolver.ResolveAsync(userId, scope, cancellationToken);
            if (!PermissionEvaluator.HoldsAll(authority.Permissions, required))
            {
                return Result<Gate>.Failure(ErrorMessages.Auth.InsufficientPermissions, ErrorType.Forbidden);
            }

            setting = await dbContext.Set<AssistantSetting>().AsNoTracking()
                .FirstOrDefaultAsync(x => x.Id == AssistantSetting.SingletonId, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Failed to read assistant permissions or switch, treating assistant tools as off");
            setting = null;
        }

        if (setting is not { IsEnabled: true }
            || !(await settingsService.GetStatusAsync(cancellationToken)).IsAvailable)
        {
            return Result<Gate>.Failure(ErrorMessages.Assistant.NotAvailable, ErrorType.NotFound);
        }

        return Result<Gate>.Success(new Gate(userId, scope, setting.ConnectionRevision, jobs));
    }

    private static AssistantJobOutput Project(RecurringJobOutput job) =>
        new(job.Id, job.Cron, job.IsPaused, job.NextExecution, job.LastExecution, job.LastRunOutcome, job.NextRetryAt);

    private static string Hash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static Result<AssistantActionResultOutput> Invalid() =>
        Result<AssistantActionResultOutput>.Failure(ErrorMessages.Assistant.ApprovalInvalid, ErrorType.Conflict);

    /// <summary>
    /// Records a platform audit event for a proposal or confirmation. Never records the token or tool output.
    /// </summary>
    private Task AuditAsync(string action, Guid userId, AssistantJobOperation operation, string? jobId, string outcome) =>
        auditService.LogAsync(action, userId: userId,
            metadata: JsonSerializer.Serialize(new
            {
                operation = Enum.IsDefined(operation) ? operation.ToString() : null,
                jobId,
                outcome,
                authorityScope = AuditAuthorityScopes.Platform
            }),
            ct: CancellationToken.None);
}
