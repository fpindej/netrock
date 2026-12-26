using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Audit.Dtos;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Audit.Services;
using MyProject.Infrastructure.Features.Jobs.Models;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Component.Tests.Services;

public class AuditServiceTests : IDisposable
{
    private readonly MyProjectDbContext _dbContext;
    private readonly FakeTimeProvider _timeProvider;
    private readonly ILogger<AuditService> _logger;
    private readonly AuditService _sut;

    private static readonly DateTime FixedUtcNow = new(2025, 6, 15, 12, 0, 0, DateTimeKind.Utc);

    public AuditServiceTests()
    {
        _dbContext = TestDbContextFactory.Create();
        _timeProvider = new FakeTimeProvider(new DateTimeOffset(FixedUtcNow, TimeSpan.Zero));
        _logger = Substitute.For<ILogger<AuditService>>();
        _sut = new AuditService(_dbContext, _timeProvider, _logger);
    }

    public void Dispose() => _dbContext.Dispose();

    #region LogAsync

    [Fact]
    public async Task LogAsync_ValidAction_PersistsAuditEvent()
    {
        var userId = Guid.NewGuid();

        await _sut.LogAsync(AuditActions.LoginSuccess, userId: userId);

        var stored = Assert.Single(_dbContext.AuditEvents);
        Assert.Equal(AuditActions.LoginSuccess, stored.Action);
        Assert.Equal(userId, stored.UserId);
        Assert.Equal(FixedUtcNow, stored.CreatedAt);
    }

    [Fact]
    public async Task LogAsync_WithAllFields_PersistsCompletely()
    {
        var userId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        const string metadata = """{"role":"Admin"}""";

        await _sut.LogAsync(
            AuditActions.AdminAssignRole,
            userId: userId,
            targetEntityType: "User",
            targetEntityId: targetId,
            metadata: metadata);

        var stored = Assert.Single(_dbContext.AuditEvents);
        Assert.Equal(AuditActions.AdminAssignRole, stored.Action);
        Assert.Equal(userId, stored.UserId);
        Assert.Equal("User", stored.TargetEntityType);
        Assert.Equal(targetId, stored.TargetEntityId);
        Assert.Equal(metadata, stored.Metadata);
    }

    [Fact]
    public async Task LogAsync_AnonymousEvent_PersistsWithNullUserId()
    {
        await _sut.LogAsync(AuditActions.LoginFailure, metadata: """{"attemptedEmail":"x@y.com"}""");

        var stored = Assert.Single(_dbContext.AuditEvents);
        Assert.Null(stored.UserId);
        Assert.Equal(AuditActions.LoginFailure, stored.Action);
    }

    [Fact]
    public async Task LogAsync_DbFailure_DoesNotThrow()
    {
        // Dispose context to force a DB failure
        _dbContext.Dispose();

        var exception = await Record.ExceptionAsync(() =>
            _sut.LogAsync(AuditActions.LoginSuccess, userId: Guid.NewGuid()));

        Assert.Null(exception);
    }

    [Fact]
    public async Task LogAsync_SaveFails_DetachesEventSoLaterSavesOnSharedContextSucceed()
    {
        // The interceptor rejects any save that still carries an added audit event, so the follow-up save
        // (standing in for session revocation on the shared scoped context) only succeeds if it was detached.
        var options = new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .AddInterceptors(new RejectAuditInsertInterceptor())
            .Options;
        await using var sharedContext = new MyProjectDbContext(options);
        var sut = new AuditService(sharedContext, _timeProvider, _logger);

        var exception = await Record.ExceptionAsync(() =>
            sut.LogAsync(AuditActions.PasswordChange, userId: Guid.NewGuid()));

        Assert.Null(exception);
        Assert.Empty(sharedContext.ChangeTracker.Entries<AuditEvent>());

        sharedContext.PausedJobs.Add(new PausedJob
        {
            Id = Guid.NewGuid(),
            JobId = "follow-up",
            OriginalCron = "* * * * *",
            PausedAt = FixedUtcNow
        });
        await sharedContext.SaveChangesAsync();

        Assert.Single(sharedContext.PausedJobs);
        Assert.Empty(sharedContext.AuditEvents);
    }

    [Fact]
    public async Task LogAsync_SaveCancelled_KeepsEventAddedSoLaterSavePersistsIt()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var exception = await Record.ExceptionAsync(() =>
            _sut.LogAsync(AuditActions.PasswordChange, userId: Guid.NewGuid(), ct: cts.Token));

        Assert.Null(exception);
        var entry = Assert.Single(_dbContext.ChangeTracker.Entries<AuditEvent>());
        Assert.Equal(EntityState.Added, entry.State);

        // Stands in for the non-cancellable session revocation save on the shared scoped context.
        await _dbContext.SaveChangesAsync(CancellationToken.None);

        var stored = Assert.Single(_dbContext.AuditEvents.AsNoTracking());
        Assert.Equal(AuditActions.PasswordChange, stored.Action);
    }

    /// <summary>
    /// Fails every save that contains an added <see cref="AuditEvent"/>, simulating a persistent audit insert failure.
    /// </summary>
    private sealed class RejectAuditInsertInterceptor : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var hasAddedAudit = eventData.Context is { } context
                && context.ChangeTracker.Entries<AuditEvent>().Any(e => e.State == EntityState.Added);

            return hasAddedAudit
                ? throw new InvalidOperationException("simulated audit insert failure")
                : ValueTask.FromResult(result);
        }
    }

    #endregion

    #region GetUserAuditEventsAsync

    [Fact]
    public async Task GetUserAuditEventsAsync_ReturnsPaginatedResults()
    {
        var userId = Guid.NewGuid();
        await SeedEventsForUser(userId, 5);

        var result = await _sut.GetUserAuditEventsAsync(userId, pageNumber: 1, pageSize: 3);

        Assert.Equal(5, result.TotalCount);
        Assert.Equal(3, result.Events.Count);
        Assert.Equal(1, result.PageNumber);
        Assert.Equal(3, result.PageSize);
    }

    [Fact]
    public async Task GetUserAuditEventsAsync_OrdersByCreatedAtDescending()
    {
        var userId = Guid.NewGuid();
        var baseTime = new DateTimeOffset(FixedUtcNow, TimeSpan.Zero);

        for (var i = 0; i < 3; i++)
        {
            _timeProvider.SetUtcNow(baseTime.AddMinutes(i));
            await _sut.LogAsync($"Action_{i}", userId: userId);
        }

        var result = await _sut.GetUserAuditEventsAsync(userId, pageNumber: 1, pageSize: 10);

        Assert.Equal("Action_2", result.Events[0].Action);
        Assert.Equal("Action_1", result.Events[1].Action);
        Assert.Equal("Action_0", result.Events[2].Action);
    }

    [Fact]
    public async Task GetUserAuditEventsAsync_IncludesEventsWhereUserIsTarget()
    {
        var actorId = Guid.NewGuid();
        var targetUserId = Guid.NewGuid();

        // Event performed BY the target user
        await _sut.LogAsync(AuditActions.LoginSuccess, userId: targetUserId);

        // Event targeting the user (performed by admin)
        await _sut.LogAsync(AuditActions.AdminLockUser, userId: actorId,
            targetEntityType: AuditTargetTypes.User, targetEntityId: targetUserId);

        var result = await _sut.GetUserAuditEventsAsync(targetUserId, pageNumber: 1, pageSize: 10);

        Assert.Equal(2, result.TotalCount);
        Assert.Contains(result.Events, e => e.Action == AuditActions.LoginSuccess);
        Assert.Contains(result.Events, e => e.Action == AuditActions.AdminLockUser);
    }

    [Fact]
    public async Task GetUserAuditEventsAsync_ExcludesUnrelatedEvents()
    {
        var userId = Guid.NewGuid();
        var otherUserId = Guid.NewGuid();

        await _sut.LogAsync(AuditActions.LoginSuccess, userId: userId);
        await _sut.LogAsync(AuditActions.LoginSuccess, userId: otherUserId);

        var result = await _sut.GetUserAuditEventsAsync(userId, pageNumber: 1, pageSize: 10);

        Assert.Equal(1, result.TotalCount);
        Assert.Single(result.Events);
    }

    [Fact]
    public async Task GetUserAuditEventsAsync_IgnoresTargetMatchesOfOtherEntityTypes()
    {
        var actorId = Guid.NewGuid();
        var sharedId = Guid.NewGuid();

        // Same id, but the events target a role and an untyped entity, not the user account
        await _sut.LogAsync(AuditActions.AdminUpdateRole, userId: actorId,
            targetEntityType: AuditTargetTypes.Role, targetEntityId: sharedId);
        await _sut.LogAsync(AuditActions.AdminDeleteRole, userId: actorId, targetEntityId: sharedId);
        await _sut.LogAsync(AuditActions.AdminLockUser, userId: actorId,
            targetEntityType: AuditTargetTypes.User, targetEntityId: sharedId);

        var result = await _sut.GetUserAuditEventsAsync(sharedId, pageNumber: 1, pageSize: 10);

        var only = Assert.Single(result.Events);
        Assert.Equal(AuditActions.AdminLockUser, only.Action);
        Assert.Equal(1, result.TotalCount);
    }

    [Fact]
    public async Task GetUserAuditEventsAsync_EmptyForUnknownUser()
    {
        var result = await _sut.GetUserAuditEventsAsync(Guid.NewGuid(), pageNumber: 1, pageSize: 10);

        Assert.Equal(0, result.TotalCount);
        Assert.Empty(result.Events);
    }

    [Fact]
    public async Task GetUserAuditEventsAsync_SecondPage_ReturnsCorrectSlice()
    {
        var userId = Guid.NewGuid();
        await SeedEventsForUser(userId, 5);

        var result = await _sut.GetUserAuditEventsAsync(userId, pageNumber: 2, pageSize: 3);

        Assert.Equal(5, result.TotalCount);
        Assert.Equal(2, result.Events.Count);
    }

    #endregion

    #region ListAuditEventsAsync

    private async Task<AuditEvent> SeedEvent(string action, Guid? userId = null, string? targetType = null,
        Guid? targetId = null, int minutes = 0, Guid? id = null)
    {
        var auditEvent = new AuditEvent
        {
            Id = id ?? Guid.NewGuid(),
            UserId = userId,
            Action = action,
            TargetEntityType = targetType,
            TargetEntityId = targetId,
            CreatedAt = FixedUtcNow.AddMinutes(minutes)
        };
        _dbContext.AuditEvents.Add(auditEvent);
        await _dbContext.SaveChangesAsync();
        return auditEvent;
    }

    [Fact]
    public async Task ListAuditEventsAsync_NoFilters_ReturnsEveryUsersEventsNewestFirst()
    {
        await SeedEvent(AuditActions.LoginSuccess, Guid.NewGuid(), minutes: 1);
        await SeedEvent(AuditActions.LoginFailure, minutes: 3);
        await SeedEvent(AuditActions.AdminCreateRole, Guid.NewGuid(), AuditTargetTypes.Role, Guid.NewGuid(), minutes: 2);

        var result = await _sut.ListAuditEventsAsync(new AuditEventFilterInput());

        Assert.Equal(3, result.TotalCount);
        Assert.Equal(
            [AuditActions.LoginFailure, AuditActions.AdminCreateRole, AuditActions.LoginSuccess],
            result.Events.Select(e => e.Action));
    }

    [Fact]
    public async Task ListAuditEventsAsync_EqualTimestamps_BreaksTiesByIdDescending()
    {
        var low = Guid.Parse("00000000-0000-0000-0000-000000000001");
        var mid = Guid.Parse("00000000-0000-0000-0000-000000000002");
        var high = Guid.Parse("00000000-0000-0000-0000-000000000003");
        await SeedEvent(AuditActions.Logout, id: mid);
        await SeedEvent(AuditActions.Logout, id: high);
        await SeedEvent(AuditActions.Logout, id: low);

        var first = await _sut.ListAuditEventsAsync(new AuditEventFilterInput { PageNumber = 1, PageSize = 2 });
        var second = await _sut.ListAuditEventsAsync(new AuditEventFilterInput { PageNumber = 2, PageSize = 2 });

        Assert.Equal([high, mid], first.Events.Select(e => e.Id));
        Assert.Equal([low], second.Events.Select(e => e.Id));
    }

    [Fact]
    public async Task ListAuditEventsAsync_Paginates()
    {
        for (var i = 0; i < 7; i++)
        {
            await SeedEvent(AuditActions.LoginSuccess, Guid.NewGuid(), minutes: i);
        }

        var result = await _sut.ListAuditEventsAsync(new AuditEventFilterInput { PageNumber = 3, PageSize = 3 });

        Assert.Equal(7, result.TotalCount);
        Assert.Equal(3, result.PageNumber);
        Assert.Equal(3, result.PageSize);
        var last = Assert.Single(result.Events);
        Assert.Equal(FixedUtcNow, last.CreatedAt);
    }

    [Fact]
    public async Task ListAuditEventsAsync_ActorFilter_MatchesOnlyEventsTheUserPerformed()
    {
        var actor = Guid.NewGuid();
        await SeedEvent(AuditActions.LoginSuccess, actor);
        // Targeting the user is not performing: unlike the user trail, the actor filter ignores targets
        await SeedEvent(AuditActions.AdminLockUser, Guid.NewGuid(), AuditTargetTypes.User, actor);
        await SeedEvent(AuditActions.LoginSuccess, Guid.NewGuid());

        var result = await _sut.ListAuditEventsAsync(new AuditEventFilterInput { ActorUserId = actor });

        var only = Assert.Single(result.Events);
        Assert.Equal(actor, only.UserId);
        Assert.Equal(1, result.TotalCount);
    }

    [Fact]
    public async Task ListAuditEventsAsync_TargetFilters_MatchTypeAndId()
    {
        var id = Guid.NewGuid();
        await SeedEvent(AuditActions.AdminUpdateRole, Guid.NewGuid(), AuditTargetTypes.Role, id);
        await SeedEvent(AuditActions.AdminLockUser, Guid.NewGuid(), AuditTargetTypes.User, id);
        await SeedEvent(AuditActions.AdminDeleteRole, Guid.NewGuid(), AuditTargetTypes.Role, Guid.NewGuid());

        var byType = await _sut.ListAuditEventsAsync(new AuditEventFilterInput
        {
            TargetEntityType = AuditTargetTypes.Role
        });
        var byId = await _sut.ListAuditEventsAsync(new AuditEventFilterInput { TargetEntityId = id });
        var both = await _sut.ListAuditEventsAsync(new AuditEventFilterInput
        {
            TargetEntityType = AuditTargetTypes.Role,
            TargetEntityId = id
        });

        Assert.Equal(2, byType.TotalCount);
        Assert.Equal(2, byId.TotalCount);
        Assert.Equal(AuditActions.AdminUpdateRole, Assert.Single(both.Events).Action);
    }

    [Fact]
    public async Task ListAuditEventsAsync_DateRange_IsInclusive()
    {
        await SeedEvent(AuditActions.Logout, minutes: -1);
        await SeedEvent(AuditActions.LoginSuccess, minutes: 0);
        await SeedEvent(AuditActions.ProfileUpdate, minutes: 5);
        await SeedEvent(AuditActions.Logout, minutes: 10);
        await SeedEvent(AuditActions.Logout, minutes: 11);

        var result = await _sut.ListAuditEventsAsync(new AuditEventFilterInput
        {
            From = FixedUtcNow,
            To = FixedUtcNow.AddMinutes(10)
        });

        Assert.Equal(3, result.TotalCount);
        Assert.All(result.Events, e =>
            Assert.InRange(e.CreatedAt, FixedUtcNow, FixedUtcNow.AddMinutes(10)));
    }

    [Fact]
    public async Task ListAuditEventsAsync_CombinedFilters_AllMustMatch()
    {
        var actor = Guid.NewGuid();
        var role = Guid.NewGuid();
        var match = await SeedEvent(AuditActions.AdminSetRolePermissions, actor, AuditTargetTypes.Role, role, 5);
        // Each of these misses exactly one filter
        await SeedEvent(AuditActions.AdminSetRolePermissions, Guid.NewGuid(), AuditTargetTypes.Role, role, 5);
        await SeedEvent(AuditActions.AdminUpdateRole, actor, AuditTargetTypes.Role, role, 5);
        await SeedEvent(AuditActions.AdminSetRolePermissions, actor, AuditTargetTypes.User, role, 5);
        await SeedEvent(AuditActions.AdminSetRolePermissions, actor, AuditTargetTypes.Role, Guid.NewGuid(), 5);
        await SeedEvent(AuditActions.AdminSetRolePermissions, actor, AuditTargetTypes.Role, role, 60);
        await SeedEvent(AuditActions.AdminSetRolePermissions, actor, AuditTargetTypes.Role, role, -60);

        var result = await _sut.ListAuditEventsAsync(new AuditEventFilterInput
        {
            ActorUserId = actor,
            Action = AuditActions.AdminSetRolePermissions,
            TargetEntityType = AuditTargetTypes.Role,
            TargetEntityId = role,
            From = FixedUtcNow,
            To = FixedUtcNow.AddMinutes(30)
        });

        Assert.Equal(1, result.TotalCount);
        Assert.Equal(match.Id, Assert.Single(result.Events).Id);
    }

    [Fact]
    public async Task ListAuditEventsAsync_ReturnsMetadataUnmasked()
    {
        // Masking is the caller's job (the controller), so the service returns stored metadata as is
        _dbContext.AuditEvents.Add(new AuditEvent
        {
            Id = Guid.NewGuid(),
            UserId = Guid.NewGuid(),
            Action = AuditActions.AdminDisableTwoFactor,
            Metadata = """{"reason":"Lost phone"}""",
            CreatedAt = FixedUtcNow
        });
        await _dbContext.SaveChangesAsync();

        var result = await _sut.ListAuditEventsAsync(new AuditEventFilterInput());

        Assert.Equal("""{"reason":"Lost phone"}""", Assert.Single(result.Events).Metadata);
    }

    #endregion

    private async Task SeedEventsForUser(Guid userId, int count)
    {
        var baseTime = new DateTimeOffset(FixedUtcNow, TimeSpan.Zero);
        for (var i = 0; i < count; i++)
        {
            _dbContext.AuditEvents.Add(new AuditEvent
            {
                Id = Guid.NewGuid(),
                UserId = userId,
                Action = $"Action_{i}",
                CreatedAt = baseTime.AddMinutes(i).UtcDateTime
            });
        }

        await _dbContext.SaveChangesAsync();
    }
}
