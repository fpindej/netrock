using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Audit.Dtos;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Audit.Services;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// The audit log query against a real PostgreSQL database, because InMemory neither translates the filters nor
/// rejects a non-UTC <see cref="DateTime"/> for a <c>timestamptz</c> column.
/// </summary>
public class AuditServicePostgresTests
{
    private static readonly DateTimeOffset Start = new(2026, 1, 1, 12, 0, 0, TimeSpan.Zero);

    [PostgresFact]
    public async Task OwnerOffers_DoNotExposeWorkspaceOrOtherNominationIdsInActivity()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var sut = new AuditService(context, new FakeTimeProvider(Start), Substitute.For<ILogger<AuditService>>());
        var target = Guid.NewGuid();
        foreach (var action in new[] { AuditActions.AdminCreateWorkspace, AuditActions.AdminIssueWorkspaceOwnerOffer,
                     AuditActions.AdminCancelWorkspaceOwnerOffer })
        {
            await sut.LogAsync(action, Guid.NewGuid(), AuditTargetTypes.User, target, """{"tenantId":"private"}""");
        }

        Assert.Equal(3, await context.AuditEvents.CountAsync(e => e.Metadata != null));
        var personal = await sut.GetUserAuditEventsAsync(target, 1, 10);
        Assert.Equal(3, personal.Events.Count);
        Assert.All(personal.Events, e => Assert.Null(e.Metadata));
    }

    [PostgresFact]
    public async Task WorkspaceLifecycle_KeepsTheWorkspaceIdInTheStoredReceiptOnly()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var sut = new AuditService(context, new FakeTimeProvider(Start), Substitute.For<ILogger<AuditService>>());
        var actor = Guid.NewGuid();
        var actions = new[]
        {
            AuditActions.AdminSuspendWorkspace, AuditActions.AdminResumeWorkspace,
            AuditActions.AdminStartWorkspaceSupport, AuditActions.AdminExitWorkspaceSupport,
            AuditActions.AdminRevokeWorkspaceSupport, AuditActions.ExpireWorkspaceSupport
        };
        foreach (var action in actions)
        {
            await sut.LogAsync(action, actor, metadata: """{"tenantId":"private"}""");
        }

        Assert.Equal(actions.Length, await context.AuditEvents.CountAsync(e => e.Metadata != null));
        var personal = await sut.GetUserAuditEventsAsync(actor, 1, 10);
        var platform = await sut.ListAuditEventsAsync(new AuditEventFilterInput { ActorUserId = actor });
        foreach (var page in new[] { personal, platform })
        {
            Assert.Equal(actions.Length, page.Events.Count);
            Assert.All(page.Events, e => Assert.Null(e.Metadata));
        }
    }

    [PostgresFact]
    public async Task OfflineTransition_CanBeFilteredWithoutExposingTheOperator()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var sut = new AuditService(context, new FakeTimeProvider(Start), Substitute.For<ILogger<AuditService>>());
        const string action = AuditActions.AdminEnableMultipleWorkspaces;
        await sut.LogAsync(action, metadata: """{"actor":"oncall","incident":"CHG-827","databaseLogin":"maintenance"}""");
        await sut.LogAsync(AuditActions.LoginSuccess, Guid.NewGuid());

        var page = await sut.ListAuditEventsAsync(new AuditEventFilterInput { Action = action });
        var receipt = Assert.Single(page.Events);
        Assert.Equal(action, receipt.Action);
        Assert.Null(receipt.Metadata);
        Assert.NotNull((await context.AuditEvents.SingleAsync(e => e.Action == action)).Metadata);
    }

    [PostgresFact]
    public async Task OfflineRecovery_StaffReferencesRemainOnlyInTheStoredReceipt()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var sut = new AuditService(context, new FakeTimeProvider(Start), Substitute.For<ILogger<AuditService>>());
        var target = Guid.NewGuid();
        var actor = Guid.NewGuid();
        await sut.LogAsync(AuditActions.AdminUnlockUser, null, AuditTargetTypes.User, target,
            """{"actor":"oncall.db","source":"offline-operator-recovery v1"}""");
        await sut.LogAsync(AuditActions.AdminUnlockUser, actor, AuditTargetTypes.User, target,
            """{"lockId":"test"}""");

        var personal = await sut.GetUserAuditEventsAsync(target, 1, 10);
        var platform = await sut.ListAuditEventsAsync(new AuditEventFilterInput { TargetEntityId = target });
        foreach (var page in new[] { personal, platform })
        {
            Assert.Null(Assert.Single(page.Events, e => e.UserId == null).Metadata);
            Assert.Contains("lockId", Assert.Single(page.Events, e => e.UserId == actor).Metadata);
        }

        var receipt = await context.AuditEvents.AsNoTracking().SingleAsync(e => e.UserId == null);
        Assert.Contains("oncall.db", receipt.Metadata);
    }

    [PostgresFact]
    public async Task ListAuditEventsAsync_CombinedFiltersAndInclusiveRange_TranslateOnPostgres()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var time = new FakeTimeProvider(Start);
        var sut = new AuditService(context, time, Substitute.For<ILogger<AuditService>>());
        var actor = Guid.NewGuid();
        var role = Guid.NewGuid();

        for (var minute = 0; minute <= 3; minute++)
        {
            time.SetUtcNow(Start.AddMinutes(minute));
            await sut.LogAsync(AuditActions.AdminSetRolePermissions, actor, AuditTargetTypes.Role, role);
            await sut.LogAsync(AuditActions.AdminUpdateRole, actor, AuditTargetTypes.Role, role);
        }

        var result = await sut.ListAuditEventsAsync(new AuditEventFilterInput
        {
            ActorUserId = actor,
            Action = AuditActions.AdminSetRolePermissions,
            TargetEntityType = AuditTargetTypes.Role,
            TargetEntityId = role,
            From = Start.AddMinutes(1).UtcDateTime,
            To = Start.AddMinutes(2).UtcDateTime,
            PageNumber = 1,
            PageSize = 10
        });

        Assert.Equal(2, result.TotalCount);
        Assert.Equal(
            [Start.AddMinutes(2).UtcDateTime, Start.AddMinutes(1).UtcDateTime],
            result.Events.Select(e => e.CreatedAt));
    }

    [PostgresFact]
    public async Task ListAuditEventsAsync_EqualTimestamps_PagesWithoutOverlap()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var sut = new AuditService(context, new FakeTimeProvider(Start), Substitute.For<ILogger<AuditService>>());

        var actor = Guid.NewGuid();
        for (var i = 0; i < 5; i++)
        {
            await sut.LogAsync(AuditActions.Logout, actor);
        }

        var seen = new List<Guid>();
        var personal = new List<Guid>();
        for (var page = 1; page <= 3; page++)
        {
            var result = await sut.ListAuditEventsAsync(new AuditEventFilterInput { PageNumber = page, PageSize = 2 });
            seen.AddRange(result.Events.Select(e => e.Id));
            var activity = await sut.GetUserAuditEventsAsync(actor, page, 2);
            personal.AddRange(activity.Events.Select(e => e.Id));
        }

        Assert.Equal(5, seen.Distinct().Count());
        Assert.Equal(seen.OrderDescending(), seen);
        Assert.Equal(seen, personal);
    }
}
