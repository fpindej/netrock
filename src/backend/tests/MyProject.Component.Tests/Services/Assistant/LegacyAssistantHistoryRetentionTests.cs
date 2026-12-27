using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Tenancy;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Jobs.RecurringJobs;
using Options = Microsoft.Extensions.Options.Options;

namespace MyProject.Component.Tests.Services.Assistant;

/// <summary>
/// Stored account-wide history has no reader or writer any more, only offline conversion, retention and the account
/// cascade. Its rows must still expire and leave with their account.
/// </summary>
public class LegacyAssistantHistoryRetentionTests
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero));
    private readonly ITenantContext _tenant = Substitute.For<ITenantContext>();
    private readonly AssistantHistoryOptions _history = new() { Enabled = true };

    private void Store(MyProject.Infrastructure.Persistence.MyProjectDbContext db, Guid owner, int slot)
    {
        var id = Guid.NewGuid();
        db.Add(new AssistantConversation
        {
            Id = id,
            UserId = owner,
            Slot = slot,
            EncryptedMetadata = "sealed",
            UpdatedAt = _clock.GetUtcNow().UtcDateTime,
            TurnCount = 1,
            Revision = Guid.NewGuid()
        });
        db.Add(new AssistantExchange { ConversationId = id, Sequence = 1, EncryptedTurn = "sealed" });
    }

    [PostgresFact]
    public async Task Cleanup_RequiresSystemScopeAndCascadesToTurnsAsDoesAccountDeletion()
    {
        var owner = Guid.NewGuid();
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var db = database.CreateContext();
        db.Users.Add(new ApplicationUser { Id = owner, UserName = "owner" });
        Store(db, owner, 0);
        await db.SaveChangesAsync();
        _clock.Advance(TimeSpan.FromDays(30));
        var job = new AssistantHistoryCleanupJob(db, _tenant, Options.Create(_history), _clock);

        _tenant.Current.Returns(TenantScope.Account);
        await Assert.ThrowsAsync<InvalidOperationException>(job.ExecuteAsync);
        Assert.Single(await db.Set<AssistantConversation>().ToListAsync());
        _tenant.Current.Returns(TenantScope.System);
        // The legacy purge commits first. This superuser connection bypasses row security, so the workspace purge,
        // whose bare DELETE would empty every workspace's history, fails its verification and refuses to run.
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(job.ExecuteAsync);
        Assert.Contains("verified workspace history row security", refused.Message, StringComparison.Ordinal);
        Assert.Empty(await db.Set<AssistantExchange>().ToListAsync());
        Assert.Empty(await db.Set<AssistantConversation>().ToListAsync());

        Store(db, owner, 1);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        db.Users.Remove(await db.Users.SingleAsync());
        await db.SaveChangesAsync();
        Assert.Empty(await db.Set<AssistantExchange>().ToListAsync());
        Assert.Empty(await db.Set<AssistantConversation>().ToListAsync());
    }
}
