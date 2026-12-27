using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Cryptography;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Assistant.Conversion;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Assistant.Services;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Shared;
using Npgsql;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// The offline legacy history conversion on the owner connection, under the production row security, against the
/// state <c>workspace-cutover.sql</c> leaves: a pending default workspace, a single-workspace installation, its platform
/// receipt and non-owner memberships for the verified members Alice, Bob and Carol. Alice has two live conversations and
/// one expired, Bob one, an operator and an unverified account one each.
/// </summary>
public sealed class LegacyAssistantHistoryConversionPostgresTests
{
    private const string AlphaTitle = "Renamed alpha";
    private const string BravoTitle = "Bravo title";

    private static readonly string[] Secrets =
        ["Renamed", "alpha", "Bravo", "question", "answer", "Operator chat", "Unverified chat"];

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _receipt = Guid.NewGuid();
    private readonly Guid _alice = Guid.NewGuid();
    private readonly Guid _aliceMember = Guid.NewGuid();
    private readonly Guid _aliceSession = Guid.NewGuid();
    private readonly Guid _bob = Guid.NewGuid();
    private readonly Guid _bobMember = Guid.NewGuid();
    private readonly Guid _bobSession = Guid.NewGuid();
    private readonly Guid _carol = Guid.NewGuid();
    private readonly Guid _carolMember = Guid.NewGuid();
    private readonly Guid _operator = Guid.NewGuid();
    private readonly Guid _unverified = Guid.NewGuid();
    private readonly Guid _platformRole = Guid.NewGuid();
    private readonly Guid _alpha = Guid.NewGuid();
    private readonly Guid _empty = Guid.NewGuid();
    private readonly Guid _expired = Guid.NewGuid();
    private readonly Guid _bravo = Guid.NewGuid();
    private readonly Guid _operatorChat = Guid.NewGuid();
    private readonly Guid _unverifiedChat = Guid.NewGuid();
    private FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 27, 9, 0, 0, TimeSpan.Zero));
    private readonly AesGcmEncryptionService _encryption = new(
        MsOptions.Create(new ExternalAuthOptions { EncryptionKey = new string('h', 32) }), "assistant-history-encryption"u8);
    private readonly AssistantOptions _options = new()
    {
        Enabled = true,
        AllowPersonalKeys = true,
        ApiKey = "platform",
        Model = "basic"
    };

    private DateTime Now => _clock.GetUtcNow().UtcDateTime;
    private DateTime Cutoff => Now.AddDays(-30);

    [Fact]
    public void CutoverSource_MatchesTheCutoverArtifact()
    {
        var artifact = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Postgres", "workspace-cutover.sql"));

        Assert.Contains($"marker CONSTANT text := '{LegacyAssistantHistoryConversion.CutoverSource}';", artifact,
            StringComparison.Ordinal);
        Assert.Contains("'AdminCreateWorkspace', 'User', s.nominee", artifact, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Command_ReviewsOnceAndAppliesOnlyTheFreshPrivateFile()
    {
        _clock = new FakeTimeProvider(DateTimeOffset.UtcNow.Date);
        await using var database = await SeedAsync();
        var owner = new NpgsqlConnectionStringBuilder(database.AdminConnectionString)
        {
            SearchPath = PostgresRestrictedRoleDatabase.Schema,
            Options = $"-c role={database.OwnerRole}"
        };
        var settings = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Database"] = owner.ConnectionString,
            ["Assistant:EncryptionKey"] = new string('h', 32)
        }).Build();

        var file = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.json");
        try
        {
            await QuiesceAsync(database, -1);
            await WorkspaceHistoryCommand.RunAsync(settings, ["--workspace-history", "review", file], default);
            var contents = await File.ReadAllTextAsync(file);
            Assert.DoesNotContain(Secrets, s => contents.Contains(s, StringComparison.OrdinalIgnoreCase));
            if (!OperatingSystem.IsWindows())
            {
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));
            }
            var apply = await WorkspaceHistoryCommand.ReadReviewAsync(file, DateTime.UtcNow.AddDays(-30), default);
            Assert.True(apply.Apply);
            Assert.Equal(2, apply.ReviewedMappings!.Count);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                WorkspaceHistoryCommand.ReadReviewAsync(file, apply.RetentionCutoff.AddHours(2), default));

            await WorkspaceHistoryCommand.RunAsync(settings, ["--workspace-history", "apply", file], default);
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                WorkspaceHistoryCommand.RunAsync(settings, ["--workspace-history", "apply", file], default));
            var check = await RunAsync(database, new(apply.RetentionCutoff));
            Assert.Equal(LegacyHistoryConversionOutcome.Reviewed, check.Outcome);
            Assert.Equal(0, check.Converted);
            Assert.Equal(3, check.LegacyConversations);
        }
        finally
        {
            File.Delete(file);
        }
    }

    [PostgresFact]
    public async Task ReviewThenApply_MovesMemberHistory_LeavesTheRest_AndTheRuntimeReadsIt()
    {
        await using var database = await SeedAsync();
        var before = await StateAsync(database);

        var review = await RunAsync(database, new(Cutoff));
        Assert.Equal(LegacyHistoryConversionOutcome.Reviewed, review.Outcome);
        Assert.Null(review.Refusal);
        Assert.Matches("^[0-9a-f]{64}$", review.Fingerprint);
        Assert.Equal((_tenant, _receipt), (review.TenantId, review.CutoverReceiptId));
        Assert.Equal(new[] { new LegacyHistoryMapping(_alice, _aliceMember), new LegacyHistoryMapping(_bob, _bobMember) }
            .OrderBy(m => m.AccountId), review.Mappings);
        Assert.Equal((6, 3, 3, 1), (review.LegacyConversations, review.Converted, review.ConvertedTurns, review.Expired));
        Assert.Equal(
            new[]
            {
                new LegacyHistoryQuarantine(_operatorChat, _operator, LegacyHistoryQuarantineReason.Operator),
                new LegacyHistoryQuarantine(_unverifiedChat, _unverified, LegacyHistoryQuarantineReason.Unverified)
            }.OrderBy(q => q.ConversationId),
            review.Quarantined);
        Assert.Equal(before, await StateAsync(database));
        // A review of the same state is deterministic.
        Assert.Equal(review.Fingerprint, (await RunAsync(database, new(Cutoff))).Fingerprint);

        var applied = await RunAsync(database, new(Cutoff, true, review.Fingerprint, review.Mappings));
        Assert.Null(applied.Refusal);
        Assert.Equal(LegacyHistoryConversionOutcome.Applied, applied.Outcome);
        Assert.Equal((review.Fingerprint, review.Converted, review.ConvertedTurns, review.Expired),
            (applied.Fingerprint, applied.Converted, applied.ConvertedTurns, applied.Expired));
        Assert.Equal(review.Mappings, applied.Mappings);
        Assert.Equal(review.Quarantined, applied.Quarantined);

        await using (var admin = Admin(database))
        {
            Assert.Equal(new[] { _expired, _operatorChat, _unverifiedChat }.Order(),
                await admin.Set<AssistantConversation>().Select(c => c.Id).OrderBy(id => id).ToListAsync());
            Assert.Equal(3, await admin.Set<AssistantExchange>().CountAsync());
            var moved = await admin.Set<WorkspaceConversation>().OrderBy(c => c.Id).ToListAsync();
            Assert.Equal(new[] { _alpha, _empty, _bravo }.Order(), moved.Select(c => c.Id));
            Assert.All(moved, c => Assert.Equal(_tenant, c.TenantId));
            Assert.Equal(_aliceMember, moved.Single(c => c.Id == _alpha).MembershipId);
            Assert.Equal(_bobMember, moved.Single(c => c.Id == _bravo).MembershipId);
            Assert.Equal((0, 2, Now.AddDays(-1)), moved.Where(c => c.Id == _alpha).Select(c => (c.Slot, c.TurnCount, c.UpdatedAt)).Single());
            Assert.Equal(3, await admin.Set<WorkspaceExchange>().CountAsync());
        }

        // A repeat finds nothing more to move and changes nothing, also on apply.
        var after = await StateAsync(database);
        var again = await RunAsync(database, new(Cutoff));
        Assert.Equal((0, 0, 1, 2), (again.Converted, again.ConvertedTurns, again.Expired, again.Quarantined.Count));
        Assert.Empty(again.Mappings);
        var reapplied = await RunAsync(database, new(Cutoff, true, again.Fingerprint, again.Mappings));
        Assert.Equal(LegacyHistoryConversionOutcome.Applied, reapplied.Outcome);
        Assert.Equal(after, await StateAsync(database));
        // The first review no longer matches the state.
        Assert.Equal(LegacyHistoryConversionRefusal.ReviewMismatch,
            (await RunAsync(database, new(Cutoff, true, review.Fingerprint, review.Mappings))).Refusal);

        await ActivateAsync(database);
        await using var db = Runtime(database);
        var alice = await ServiceAsync(db, _alice, _aliceSession);
        var list = (await alice.ListAsync(default)).Value.Conversations;
        Assert.Equal(new[] { AlphaTitle, string.Empty }.Order(), list.Select(c => c.Title).Order());
        var read = await alice.GetAsync(_alpha, default);
        Assert.True(read.IsSuccess, read.Error?.Code);
        Assert.Equal(AlphaTitle, read.Value.Summary.Title);
        Assert.Equal(["Alpha question 1", "Alpha question 2"], read.Value.Turns.Select(t => t.Question));
        Assert.Equal(["Alpha answer 1", "Alpha answer 2"], read.Value.Turns.Select(t => t.Answer));
        Assert.Equal(Now.AddDays(-1).AddMinutes(-2), read.Value.Turns[0].CreatedAt);
        // The moved conversation keeps working: its bound destination and content version accept another turn.
        var prepared = await alice.PrepareAsync(_alpha, "Default", "basic", false, default);
        Assert.True(prepared.IsSuccess, prepared.Error?.Code);
        Assert.Equal(2, prepared.Value.Turns.Count);
        Assert.True((await alice.AppendAsync(prepared.Value, "Third", new AssistantAnswerOutput("ok", "basic") { Provider = "Default" },
            default)).IsSuccess);
        Assert.True((await alice.GetAsync(_empty, default)).IsSuccess);

        var bob = await ServiceAsync(db, _bob, _bobSession);
        var bobList = (await bob.ListAsync(default)).Value.Conversations;
        Assert.Equal(BravoTitle, Assert.Single(bobList).Title);
        Assert.Equal(ErrorType.NotFound, (await bob.GetAsync(_alpha, default)).ErrorType);
        Assert.Equal(ErrorType.NotFound, (await alice.GetAsync(_bravo, default)).ErrorType);
    }

    [PostgresFact]
    public async Task ASecondPass_MovesIntoAMembershipThatAlreadyHoldsMovedHistory()
    {
        await using var database = await SeedAsync();
        var first = await RunAsync(database, new(Cutoff));
        Assert.Equal(LegacyHistoryConversionOutcome.Applied,
            (await RunAsync(database, new(Cutoff, true, first.Fingerprint, first.Mappings))).Outcome);

        // A longer retention reviewed later also moves the conversation the first pass left as expired.
        var longer = Now.AddDays(-50);
        var second = await RunAsync(database, new(longer));
        Assert.Equal((1, 1, 0), (second.Converted, second.ConvertedTurns, second.Expired));
        Assert.Equal([new LegacyHistoryMapping(_alice, _aliceMember)], second.Mappings);
        var applied = await RunAsync(database, new(longer, true, second.Fingerprint, second.Mappings));

        Assert.Null(applied.Refusal);
        Assert.Equal(LegacyHistoryConversionOutcome.Applied, applied.Outcome);
        await using var admin = Admin(database);
        Assert.Equal(3, await admin.Set<WorkspaceConversation>().CountAsync(c => c.MembershipId == _aliceMember));
        Assert.Equal((2, 0, 2), (await admin.Set<WorkspaceConversation>().Where(c => c.Id == _expired).Select(c => c.Slot).SingleAsync(),
            await admin.Set<AssistantConversation>().CountAsync(c => c.UserId == _alice),
            await admin.Set<AssistantConversation>().CountAsync()));
    }

    [PostgresFact]
    public async Task Apply_NeedsTheExactReview()
    {
        await using var database = await SeedAsync();
        var before = await StateAsync(database);
        var review = await RunAsync(database, new(Cutoff));
        var swapped = new[] { new LegacyHistoryMapping(_alice, _bobMember), new LegacyHistoryMapping(_bob, _aliceMember) };
        var partial = new[] { new LegacyHistoryMapping(_alice, _aliceMember) };
        var extra = review.Mappings.Append(new LegacyHistoryMapping(_carol, _carolMember)).ToArray();

        Assert.Equal(LegacyHistoryConversionRefusal.InvalidRequest, (await RunAsync(database, new(Cutoff, true))).Refusal);
        Assert.Equal(LegacyHistoryConversionRefusal.InvalidRequest,
            (await RunAsync(database, new(Cutoff, true, review.Fingerprint))).Refusal);
        Assert.Equal(LegacyHistoryConversionRefusal.InvalidRequest,
            (await RunAsync(database, new(DateTime.SpecifyKind(Cutoff, DateTimeKind.Unspecified)))).Refusal);
        Assert.Equal(LegacyHistoryConversionRefusal.InvalidRequest,
            (await RunAsync(database, new(Cutoff, true, "NOT-A-FINGERPRINT", review.Mappings))).Refusal);
        Assert.Equal(LegacyHistoryConversionRefusal.InvalidRequest,
            (await RunAsync(database, new(Cutoff, true, review.Fingerprint, [.. review.Mappings, review.Mappings[0]]))).Refusal);
        Assert.Equal(LegacyHistoryConversionRefusal.ReviewMismatch,
            (await RunAsync(database, new(Cutoff, true, new string('0', 64), review.Mappings))).Refusal);
        foreach (var mappings in new[] { swapped, partial, extra })
        {
            var refused = await RunAsync(database, new(Cutoff, true, review.Fingerprint, mappings));
            Assert.Equal(LegacyHistoryConversionRefusal.ReviewMismatch, refused.Refusal);
            // The current decisions are reported for a new review.
            Assert.Equal(review.Mappings, refused.Mappings);
        }
        // A different retention cutoff is a different plan.
        Assert.Equal(LegacyHistoryConversionRefusal.ReviewMismatch,
            (await RunAsync(database, new(Cutoff.AddDays(-30), true, review.Fingerprint, review.Mappings))).Refusal);
        Assert.Equal(before, await StateAsync(database));
    }

    [PostgresFact]
    public async Task Apply_AfterARejoin_RefusesTheReviewedMembership()
    {
        await using var database = await SeedAsync();
        var review = await RunAsync(database, new(Cutoff));
        var rejoined = Guid.NewGuid();
        await using (var admin = Admin(database))
        {
            // Leaving and rejoining makes a new principal. Its count matches the receipt and it leaves no receipt here.
            admin.Remove(await admin.Set<WorkspaceMembership>().SingleAsync(m => m.Id == _aliceMember));
            await admin.SaveChangesAsync();
            admin.Add(new WorkspaceMembership { TenantId = _tenant, Id = rejoined, UserId = _alice });
            await admin.SaveChangesAsync();
        }
        var before = await StateAsync(database);

        var refused = await RunAsync(database, new(Cutoff, true, review.Fingerprint, review.Mappings));

        Assert.Equal(LegacyHistoryConversionRefusal.ReviewMismatch, refused.Refusal);
        Assert.Contains(new LegacyHistoryMapping(_alice, rejoined), refused.Mappings);
        Assert.NotEqual(review.Fingerprint, refused.Fingerprint);
        Assert.Equal(before, await StateAsync(database));
    }

    [PostgresFact]
    public async Task ChangesAfterTheCutover_RefuseTheWholeRun()
    {
        var changes = new Dictionary<string, Func<MyProjectDbContext, Task>>
        {
            ["active"] = db => db.Set<Workspace>().ExecuteUpdateAsync(s => s.SetProperty(w => w.Status, WorkspaceStatus.Active)),
            ["owner"] = db => db.Set<WorkspaceMembership>().Where(m => m.Id == _carolMember)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.IsOwner, true)),
            ["suspended"] = db => db.Set<WorkspaceMembership>().Where(m => m.Id == _carolMember)
                .ExecuteUpdateAsync(s => s.SetProperty(m => m.IsSuspended, true)),
            ["receipt"] = db =>
            {
                db.Add(new WorkspaceAuditEvent
                {
                    TenantId = _tenant,
                    Id = Guid.NewGuid(),
                    ActorMembershipId = _carolMember,
                    Action = InitialWorkspaceMembership.EnrolledAction,
                    OccurredAt = Now
                });
                return db.SaveChangesAsync();
            },
            ["count"] = db => db.Database.ExecuteSqlAsync($$"""
                UPDATE audit."AuditEvents" SET "Metadata" = jsonb_set("Metadata", '{members}', '4') WHERE "Id" = {{_receipt}}
                """),
            ["legacy write"] = db => db.Set<AssistantConversation>().Where(c => c.Id == _bravo)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.UpdatedAt, Now.AddMinutes(1)))
        };

        foreach (var (name, change) in changes)
        {
            await using var database = await SeedAsync();
            await using (var admin = Admin(database))
            {
                await change(admin);
            }
            var before = await StateAsync(database);

            var report = await RunAsync(database, new(Cutoff));

            Assert.True(report.Refusal == LegacyHistoryConversionRefusal.ChangedAfterCutover, name);
            Assert.Null(report.Fingerprint);
            Assert.Equal(before, await StateAsync(database));
        }
    }

    [PostgresFact]
    public async Task AccountsThatNoLongerMatchTheCutover_RefuseTheWholeRun()
    {
        var changes = new Dictionary<string, Func<MyProjectDbContext, Task>>
        {
            // A member promoted to operator keeps its membership but would no longer get one.
            ["operator"] = db =>
            {
                db.Add(new IdentityUserRole<Guid> { UserId = _bob, RoleId = _platformRole });
                return db.SaveChangesAsync();
            },
            ["unconfirmed"] = db => db.Users.Where(u => u.Id == _bob)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailConfirmed, false)),
            // An operator demoted to a verified member has history but no membership. Never guess one.
            ["demoted"] = db => db.UserRoles.Where(r => r.UserId == _operator).ExecuteDeleteAsync()
        };

        foreach (var (name, change) in changes)
        {
            await using var database = await SeedAsync();
            await using (var admin = Admin(database))
            {
                await change(admin);
            }
            var before = await StateAsync(database);

            var report = await RunAsync(database, new(Cutoff));

            Assert.True(report.Refusal == LegacyHistoryConversionRefusal.AccountStateChanged, name);
            Assert.Empty(report.Mappings);
            Assert.Equal(before, await StateAsync(database));
        }
    }

    [PostgresFact]
    public async Task WithoutTheCutoverEvidence_Refuses()
    {
        var changes = new Dictionary<string, Func<MyProjectDbContext, Task>>
        {
            ["no receipt"] = db => db.Set<AuditEvent>().Where(e => e.Id == _receipt).ExecuteDeleteAsync(),
            ["foreign source"] = db => db.Database.ExecuteSqlAsync($$"""
                UPDATE audit."AuditEvents" SET "Metadata" = jsonb_set("Metadata", '{source}', '"workspace-cutover v1"') WHERE "Id" = {{_receipt}}
                """),
            ["two receipts"] = db =>
            {
                db.Add(Receipt(Guid.NewGuid()));
                return db.SaveChangesAsync();
            },
            ["multiple"] = db => db.Database.ExecuteSqlAsync($"""UPDATE auth."WorkspaceInstallation" SET "Multiple" = true"""),
            ["no installation"] = db => db.Database.ExecuteSqlAsync($"""DELETE FROM auth."WorkspaceInstallation" """)
        };

        foreach (var (name, change) in changes)
        {
            await using var database = await SeedAsync();
            await using (var admin = Admin(database))
            {
                await change(admin);
            }
            var before = await StateAsync(database);

            var report = await RunAsync(database, new(Cutoff));

            Assert.True(report.Refusal == LegacyHistoryConversionRefusal.NotCutOver, name);
            Assert.Equal(before, await StateAsync(database));
        }
    }

    [PostgresFact]
    public async Task UnreadableHistory_RefusesTheWholeRun_AndNamesTheConversations()
    {
        await using var database = await SeedAsync();
        var before = await StateAsync(database);

        // A wrong key opens nothing. It never reads as "quarantine everything".
        var wrongKey = new AesGcmEncryptionService(
            MsOptions.Create(new ExternalAuthOptions { EncryptionKey = new string('x', 32) }), "assistant-history-encryption"u8);
        var report = await RunAsync(database, new(Cutoff), wrongKey);
        Assert.Equal(LegacyHistoryConversionRefusal.UnreadableHistory, report.Refusal);
        Assert.Equal(new[] { _alpha, _empty, _bravo }.Order(), report.Problems.Order());
        Assert.Equal(before, await StateAsync(database));

        var tampering = new Dictionary<string, Func<MyProjectDbContext, Task>>
        {
            ["gap"] = db => db.Set<AssistantExchange>().Where(e => e.ConversationId == _alpha && e.Sequence == 1).ExecuteDeleteAsync(),
            ["extra turn"] = async db =>
            {
                var turn = await db.Set<AssistantExchange>().AsNoTracking().SingleAsync(e => e.ConversationId == _alpha && e.Sequence == 2);
                db.Add(new AssistantExchange { ConversationId = _alpha, Sequence = 3, EncryptedTurn = turn.EncryptedTurn });
                await db.SaveChangesAsync();
            },
            ["count"] = db => db.Set<AssistantConversation>().Where(c => c.Id == _alpha)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.TurnCount, 1)),
            // Bob's sealed metadata copied onto Alice's conversation does not open for her.
            ["swapped"] = async db =>
            {
                var bravo = await db.Set<AssistantConversation>().AsNoTracking().SingleAsync(c => c.Id == _bravo);
                await db.Set<AssistantConversation>().Where(c => c.Id == _alpha)
                    .ExecuteUpdateAsync(s => s.SetProperty(c => c.EncryptedMetadata, bravo.EncryptedMetadata));
            },
            ["corrupt turn"] = db => db.Set<AssistantExchange>().Where(e => e.ConversationId == _alpha && e.Sequence == 2)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.EncryptedTurn, "AAAA"))
        };
        foreach (var (name, change) in tampering)
        {
            await using var tampered = await SeedAsync();
            await using (var admin = Admin(tampered))
            {
                await change(admin);
            }
            var state = await StateAsync(tampered);

            var refused = await RunAsync(tampered, new(Cutoff));

            Assert.True(refused.Refusal == LegacyHistoryConversionRefusal.UnreadableHistory, name);
            Assert.Equal([_alpha], refused.Problems);
            Assert.Equal(state, await StateAsync(tampered));
        }
    }

    [PostgresFact]
    public async Task AnOccupiedIdOrSlot_RefusesTheWholeRun()
    {
        foreach (var (id, slot) in new[] { (_alpha, 9), (Guid.NewGuid(), 0) })
        {
            await using var database = await SeedAsync();
            await using (var admin = Admin(database))
            {
                admin.Add(new WorkspaceConversation
                {
                    TenantId = _tenant,
                    Id = id,
                    MembershipId = _aliceMember,
                    Slot = slot,
                    EncryptedMetadata = "x",
                    UpdatedAt = Now.AddDays(-3),
                    Revision = Guid.NewGuid()
                });
                await admin.SaveChangesAsync();
            }
            var before = await StateAsync(database);

            var report = await RunAsync(database, new(Cutoff));

            Assert.Equal(LegacyHistoryConversionRefusal.Collision, report.Refusal);
            Assert.Equal([_alpha], report.Problems);
            Assert.Equal(before, await StateAsync(database));
        }
    }

    [PostgresFact]
    public async Task AnIdTakenByAnotherMembership_IsACollision()
    {
        await using var database = await SeedAsync();
        await using (var admin = Admin(database))
        {
            // Hidden from Alice's scope, still refused by the primary key.
            admin.Add(new WorkspaceConversation
            {
                TenantId = _tenant,
                Id = _alpha,
                MembershipId = _carolMember,
                Slot = 0,
                EncryptedMetadata = "x",
                UpdatedAt = Now.AddDays(-3),
                Revision = Guid.NewGuid()
            });
            await admin.SaveChangesAsync();
        }
        var before = await StateAsync(database);

        var report = await RunAsync(database, new(Cutoff));

        Assert.Equal(LegacyHistoryConversionRefusal.Collision, report.Refusal);
        Assert.Equal(before, await StateAsync(database));
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentActivity_IsRefused(bool canIdentifyBackends)
    {
        await using var database = await SeedAsync(canIdentifyBackends);
        var before = await StateAsync(database);

        await using (var owner = await OwnerAsync(database))
        {
            await QuiesceAsync(database, owner.ProcessID);
            await using var client = await database.CreateRuntimeDataSource().OpenConnectionAsync();
            Assert.Equal(LegacyHistoryConversionRefusal.OtherClients,
                (await Conversion().RunAsync(owner, new(Cutoff), default)).Refusal);
        }

        await using (var owner = await OwnerAsync(database))
        {
            await QuiesceAsync(database, owner.ProcessID);
            await using var writer = new NpgsqlConnection(Unpooled(database.AdminConnectionString));
            await writer.OpenAsync();
            await using var transaction = await writer.BeginTransactionAsync();
            await using (var hold = new NpgsqlCommand(
                $"""LOCK TABLE {PostgresRestrictedRoleDatabase.Schema}."AssistantConversations" IN ROW EXCLUSIVE MODE""", writer, transaction))
            {
                await hold.ExecuteNonQueryAsync();
            }

            var report = await Conversion().RunAsync(owner, new(Cutoff), default);

            Assert.Equal(LegacyHistoryConversionRefusal.Busy, report.Refusal);
            // The connection is usable again, with no transaction left open.
            await using var probe = new NpgsqlCommand("SELECT 1", owner);
            Assert.Equal(1, await probe.ExecuteScalarAsync());
        }

        Assert.Equal(before, await StateAsync(database));
    }

    [PostgresFact]
    public async Task UnsafeConnections_AreRefused()
    {
        await using var database = await SeedAsync();
        var before = await StateAsync(database);

        // The superuser login bypasses row security.
        await using (var superuser = new NpgsqlConnection(Unpooled(database.AdminConnectionString)))
        {
            await superuser.OpenAsync();
            await using var path = new NpgsqlCommand($"SET search_path = {PostgresRestrictedRoleDatabase.Schema}", superuser);
            await path.ExecuteNonQueryAsync();
            await QuiesceAsync(database, superuser.ProcessID);
            Assert.Equal(LegacyHistoryConversionRefusal.UnsafeConnection,
                (await Conversion().RunAsync(superuser, new(Cutoff), default)).Refusal);
        }

        // A scope left on the connection.
        await using (var owner = await OwnerAsync(database))
        {
            await using var scope = new NpgsqlCommand($"SELECT set_config('app.tenant_id', '{_tenant}', false)", owner);
            await scope.ExecuteNonQueryAsync();
            await QuiesceAsync(database, owner.ProcessID);
            Assert.Equal(LegacyHistoryConversionRefusal.UnsafeConnection,
                (await Conversion().RunAsync(owner, new(Cutoff), default)).Refusal);
        }

        // A transaction the caller already opened.
        await using (var owner = await OwnerAsync(database))
        {
            await using var transaction = await owner.BeginTransactionAsync();
            Assert.Equal(LegacyHistoryConversionRefusal.UnsafeConnection,
                (await Conversion().RunAsync(owner, new(Cutoff), default)).Refusal);
        }

        // A login that does not own the tables.
        await using (var runtime = await database.CreateRuntimeDataSource(
            b => b.SearchPath = PostgresRestrictedRoleDatabase.Schema).OpenConnectionAsync())
        {
            await QuiesceAsync(database, runtime.ProcessID);
            Assert.Equal(LegacyHistoryConversionRefusal.UnsafeConnection,
                (await Conversion().RunAsync(runtime, new(Cutoff), default)).Refusal);
        }

        await using var closed = new NpgsqlConnection(Unpooled(database.AdminConnectionString));
        Assert.Equal(LegacyHistoryConversionRefusal.UnsafeConnection,
            (await Conversion().RunAsync(closed, new(Cutoff), default)).Refusal);
        Assert.Equal(before, await StateAsync(database));
    }

    [PostgresFact]
    public async Task WithoutForcedRowSecurity_Refuses()
    {
        await using var database = await SeedAsync();
        await using (var owner = await OwnerAsync(database))
        {
            await using var unforce = new NpgsqlCommand("""ALTER TABLE auth."WorkspaceConversations" NO FORCE ROW LEVEL SECURITY""", owner);
            await unforce.ExecuteNonQueryAsync();
        }
        var before = await StateAsync(database);

        Assert.Equal(LegacyHistoryConversionRefusal.RowSecurityMissing, (await RunAsync(database, new(Cutoff))).Refusal);
        Assert.Equal(before, await StateAsync(database));
    }

    [PostgresFact]
    public async Task AFailureDuringApply_LeavesNothingBehind()
    {
        await using var database = await SeedAsync();
        var review = await RunAsync(database, new(Cutoff));
        var before = await StateAsync(database);
        // The third sealed value is in the middle of Alice's or Bob's writes.
        var flaky = new FailingEncryption(_encryption) { FailOnCall = 3 };

        await using (var owner = await OwnerAsync(database))
        {
            await QuiesceAsync(database, owner.ProcessID);
            var failure = await Assert.ThrowsAsync<TimeoutException>(() => new LegacyAssistantHistoryConversion(flaky)
                .RunAsync(owner, new(Cutoff, true, review.Fingerprint, review.Mappings), default));
            Assert.DoesNotContain(Secrets, s => failure.Message.Contains(s, StringComparison.OrdinalIgnoreCase));
        }

        Assert.Equal(before, await StateAsync(database));
        Assert.Equal(LegacyHistoryConversionOutcome.Applied,
            (await RunAsync(database, new(Cutoff, true, review.Fingerprint, review.Mappings))).Outcome);
    }

    /// <summary>Throws on one encryption, standing in for any failure between the first write and the commit.</summary>
    private sealed class FailingEncryption(ISecretEncryptionService inner) : ISecretEncryptionService
    {
        private int _calls;

        public int FailOnCall { get; init; }

        public string Encrypt(string plaintext) =>
            ++_calls == FailOnCall ? throw new TimeoutException("Simulated failure.") : inner.Encrypt(plaintext);

        public string Decrypt(string ciphertext) => inner.Decrypt(ciphertext);
    }

    private LegacyAssistantHistoryConversion Conversion(ISecretEncryptionService? encryption = null) =>
        new(encryption ?? _encryption);

    // Runs one conversion on a fresh owner connection with every other client of the database gone, and checks that
    // the report carries no content.
    private async Task<LegacyHistoryConversionReport> RunAsync(PostgresRestrictedRoleDatabase database,
        LegacyHistoryConversionRequest request, ISecretEncryptionService? encryption = null)
    {
        await using var owner = await OwnerAsync(database);
        await QuiesceAsync(database, owner.ProcessID);
        var report = await Conversion(encryption).RunAsync(owner, request, default);
        var json = JsonSerializer.Serialize(report);
        Assert.DoesNotContain(Secrets, s => json.Contains(s, StringComparison.OrdinalIgnoreCase));
        return report;
    }

    // The maintenance session: the superuser login switched to the non-login owner role, as SET ROLE app_owner would.
    private static async Task<NpgsqlConnection> OwnerAsync(PostgresRestrictedRoleDatabase database)
    {
        var connection = new NpgsqlConnection(Unpooled(database.AdminConnectionString));
        await connection.OpenAsync();
        await using var setup = new NpgsqlCommand(
            $"SET ROLE {database.OwnerRole}; SET search_path = {PostgresRestrictedRoleDatabase.Schema}", connection);
        await setup.ExecuteNonQueryAsync();
        return connection;
    }

    // Ends the idle pooled sessions the fixture leaves, so only the given session and deliberate clients remain.
    private static async Task QuiesceAsync(PostgresRestrictedRoleDatabase database, int keep)
    {
        await using var maintenance = new NpgsqlConnection(Unpooled(PostgresFactAttribute.ConnectionString!));
        await maintenance.OpenAsync();
        for (var attempt = 0; attempt < 100; attempt++)
        {
            await using var command = new NpgsqlCommand("""
                SELECT count(pg_terminate_backend(pid)) FROM pg_stat_activity
                WHERE datname = @database AND pid <> @keep AND backend_type = 'client backend'
                """, maintenance);
            command.Parameters.AddWithValue("database", database.DatabaseName);
            command.Parameters.AddWithValue("keep", keep);
            if ((long)(await command.ExecuteScalarAsync())! == 0)
            {
                return;
            }
            await Task.Delay(50);
        }
        throw new InvalidOperationException("Other sessions did not end.");
    }

    // Every legacy and workspace history row, as the superuser sees them.
    private static async Task<string> StateAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var connection = new NpgsqlConnection(Unpooled(database.AdminConnectionString));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"""
            SELECT concat_ws('|',
                (SELECT string_agg(concat_ws(',', "Id", "UserId", "Slot", "UpdatedAt", "TurnCount", "Revision", md5("EncryptedMetadata")), ';' ORDER BY "Id")
                 FROM {PostgresRestrictedRoleDatabase.Schema}."AssistantConversations"),
                (SELECT string_agg(concat_ws(',', "ConversationId", "Sequence", md5("EncryptedTurn")), ';' ORDER BY "ConversationId", "Sequence")
                 FROM {PostgresRestrictedRoleDatabase.Schema}."AssistantExchanges"),
                (SELECT string_agg(concat_ws(',', "TenantId", "Id", "MembershipId", "Revision", md5("EncryptedMetadata")), ';' ORDER BY "Id")
                 FROM auth."WorkspaceConversations"),
                (SELECT string_agg(concat_ws(',', "ConversationId", "Sequence", md5("EncryptedTurn")), ';' ORDER BY "ConversationId", "Sequence")
                 FROM auth."WorkspaceExchanges"),
                (SELECT string_agg(concat_ws(',', c.relname, c.relforcerowsecurity), ';' ORDER BY c.relname)
                 FROM pg_class c WHERE c.relnamespace = 'auth'::regnamespace AND c.relkind = 'r'))
            """, connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    // The state workspace-cutover.sql leaves, plus single-tenant history sealed by the legacy service format.
    private async Task<PostgresRestrictedRoleDatabase> SeedAsync(bool canIdentifyBackends = true)
    {
        var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        try
        {
            await using var db = Admin(database);
            // The offline command refuses even unidentified sessions. Allow the synthetic owner to
            // distinguish autovacuum from clients in success cases. Keep the restricted login unchanged.
            if (canIdentifyBackends)
            {
                await using var connection = new NpgsqlConnection(Unpooled(database.AdminConnectionString));
                await connection.OpenAsync();
                await using var grant = new NpgsqlCommand(
                    $"GRANT pg_read_all_stats TO {database.OwnerRole} WITH INHERIT TRUE, SET FALSE", connection);
                await grant.ExecuteNonQueryAsync();
            }
            db.Roles.Add(new ApplicationRole
            {
                Id = _platformRole,
                Name = AppRoles.Superuser,
                NormalizedName = AppRoles.Superuser.ToUpperInvariant(),
                IsSystem = true,
                Rank = 300,
                Scope = RoleScope.Platform,
                GrantsAllPermissions = true
            });
            db.AddRange(
                User(_alice, "alice", confirmed: true),
                User(_bob, "bob", confirmed: true),
                User(_carol, "carol", confirmed: true),
                User(_operator, "operator", confirmed: true),
                User(_unverified, "unverified", confirmed: false),
                new IdentityUserRole<Guid> { UserId = _operator, RoleId = _platformRole },
                new Workspace { Id = _tenant, Name = "Team", Status = WorkspaceStatus.Pending });
            await db.SaveChangesAsync();
            db.AddRange(
                new WorkspaceInstallation { DefaultWorkspaceId = _tenant, Multiple = false },
                new WorkspaceMembership { TenantId = _tenant, Id = _aliceMember, UserId = _alice },
                new WorkspaceMembership { TenantId = _tenant, Id = _bobMember, UserId = _bob },
                new WorkspaceMembership { TenantId = _tenant, Id = _carolMember, UserId = _carol },
                Receipt(_receipt));

            var target = Target();
            var alphaRevision = Guid.NewGuid();
            Legacy(db, _alpha, _alice, 0, Now.AddDays(-1), new AssistantHistoryLegacyMetadata(AlphaTitle, target,
                new AssistantHistoryContentVersion(alphaRevision, 2)), "Alpha", 2, alphaRevision);
            Legacy(db, _empty, _alice, 1, Now.AddDays(-2), new AssistantHistoryLegacyMetadata(string.Empty, null), "Empty", 0);
            Legacy(db, _expired, _alice, 2, Now.AddDays(-40), new AssistantHistoryLegacyMetadata("Old alpha", target), "Old alpha", 1);
            Legacy(db, _bravo, _bob, 0, Now.AddDays(-3), new AssistantHistoryLegacyMetadata(BravoTitle, target), "Bravo", 1);
            Legacy(db, _operatorChat, _operator, 0, Now.AddDays(-1),
                new AssistantHistoryLegacyMetadata("Operator chat", target), "Operator chat", 1);
            Legacy(db, _unverifiedChat, _unverified, 0, Now.AddDays(-1),
                new AssistantHistoryLegacyMetadata("Unverified chat", target), "Unverified chat", 1);
            await db.SaveChangesAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    private AuditEvent Receipt(Guid id) => new()
    {
        Id = id,
        UserId = null,
        Action = "AdminCreateWorkspace",
        TargetEntityType = "User",
        TargetEntityId = _carol,
        Metadata = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["tenantId"] = _tenant,
            ["source"] = LegacyAssistantHistoryConversion.CutoverSource,
            ["members"] = 3,
            ["authorityScope"] = "platform"
        }),
        CreatedAt = Now
    };

    private static ApplicationUser User(Guid id, string name, bool confirmed) =>
        new() { Id = id, UserName = name, EmailConfirmed = confirmed, SecurityStamp = "stamp" };

    private AssistantHistoryDestination Target()
    {
        var destination = _options.Catalog()["Default"];
        return new AssistantHistoryDestination("Default", "basic", destination.BaseUrl, destination.Protocol, false);
    }

    // Seals one legacy conversation exactly as the retired account-wide history service did.
    private void Legacy(MyProjectDbContext db, Guid id, Guid owner, int slot, DateTime updatedAt,
        AssistantHistoryLegacyMetadata metadata, string label, int turns, Guid? revision = null)
    {
        var codec = new AssistantHistoryCodec(_encryption);
        db.Add(new AssistantConversation
        {
            Id = id,
            UserId = owner,
            Slot = slot,
            UpdatedAt = updatedAt,
            TurnCount = turns,
            Revision = revision ?? Guid.NewGuid(),
            EncryptedMetadata = codec.SealLegacy(owner, id, 0, metadata)
        });
        for (var sequence = 1; sequence <= turns; sequence++)
        {
            var turn = new AssistantHistoryTurn($"{label} question {sequence}", $"{label} answer {sequence}", "basic", "Default",
                updatedAt.AddMinutes(sequence - 3));
            db.Add(new AssistantExchange { ConversationId = id, Sequence = sequence, EncryptedTurn = codec.SealLegacy(owner, id, sequence, turn) });
        }
    }

    // What activation adds before the workspace serves members: an owner, an active workspace, grants, policy and sessions.
    private async Task ActivateAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var db = Admin(database);
        var role = Guid.NewGuid();
        await db.Set<Workspace>().ExecuteUpdateAsync(s => s.SetProperty(w => w.Status, WorkspaceStatus.Active));
        await db.Set<WorkspaceMembership>().Where(m => m.Id == _aliceMember).ExecuteUpdateAsync(s => s.SetProperty(m => m.IsOwner, true));
        db.AddRange(
            new UserSession { Id = _aliceSession, UserId = _alice, CreatedAt = Now, ExpiresAt = Now.AddDays(400), IsPersistent = true },
            new UserSession { Id = _bobSession, UserId = _bob, CreatedAt = Now, ExpiresAt = Now.AddDays(400), IsPersistent = true },
            new AssistantSetting
            {
                Id = AssistantSetting.SingletonId,
                IsEnabled = true,
                Revision = Guid.NewGuid(),
                ConnectionRevision = Guid.NewGuid(),
                UpdatedAt = Now
            },
            new WorkspaceRole { TenantId = _tenant, Id = role, Rank = 0, Name = "Staff", NormalizedName = "STAFF" },
            new WorkspaceRoleAssignment { TenantId = _tenant, RoleId = role, MembershipId = _aliceMember },
            new WorkspaceRoleAssignment { TenantId = _tenant, RoleId = role, MembershipId = _bobMember },
            new WorkspaceRolePermission { TenantId = _tenant, RoleId = role, Permission = AppPermissions.Assistant.Use },
            new WorkspaceRolePermission { TenantId = _tenant, RoleId = role, Permission = AppPermissions.Assistant.History },
            new AssistantWorkspacePolicy
            {
                TenantId = _tenant,
                Revision = Guid.NewGuid(),
                IsEnabled = true,
                HistoryEnabled = true,
                MemberLimit = 100,
                WorkspaceLimit = 100
            });
        await db.SaveChangesAsync();
    }

    // The production history service, as the restricted runtime login in the workspace scope.
    private async Task<IAssistantHistoryService> ServiceAsync(MyProjectDbContext db, Guid userId, Guid sessionId)
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.Current.Returns(TenantScope.ForTenant(_tenant));
        var caller = Substitute.For<IUserContext>();
        caller.UserId.Returns(userId);
        caller.HasPermission(Arg.Any<string>()).Returns(false);
        var admission = new WorkspaceAdmission();
        admission.Bind((await db.ReadWorkspaceAuthorityAsync(userId, tenant.Current))!);
        var context = new DefaultHttpContext();
        context.Features.Set(new ValidatedSession(userId, sessionId, HashHelper.Sha256("stamp")));
        var http = Substitute.For<IHttpContextAccessor>();
        http.HttpContext.Returns(context);
        var options = MsOptions.Create(_options);
        var history = MsOptions.Create(new AssistantHistoryOptions { Enabled = true });
        var access = new WorkspaceAssistantAccess(db, tenant, admission, http, caller, _clock, options, history);
        return new WorkspaceAssistantHistoryService(db, access, history, options, _encryption, _clock);
    }

    private static string Unpooled(string connectionString) =>
        new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false }.ConnectionString;

    private static MyProjectDbContext Admin(PostgresRestrictedRoleDatabase database) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(new NpgsqlConnectionStringBuilder(database.AdminConnectionString)
        { SearchPath = PostgresRestrictedRoleDatabase.Schema, Pooling = false }.ConnectionString).Options);

    private static MyProjectDbContext Runtime(PostgresRestrictedRoleDatabase database) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(database.CreateRuntimeDataSource(
            builder => builder.SearchPath = PostgresRestrictedRoleDatabase.Schema),
            o => o.EnableRetryOnFailure()).Options);
}
