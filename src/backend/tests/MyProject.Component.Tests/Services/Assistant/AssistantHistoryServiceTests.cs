using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Assistant.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Jobs.RecurringJobs;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;
using Options = Microsoft.Extensions.Options.Options;

namespace MyProject.Component.Tests.Services.Assistant;

public class AssistantHistoryServiceTests : IDisposable
{
    private readonly MyProjectDbContext _db = TestDbContextFactory.Create();
    private readonly IUserContext _user = Substitute.For<IUserContext>();
    private readonly ITenantContext _tenant = Substitute.For<ITenantContext>();
    private readonly IAssistantSettingsService _settings = Substitute.For<IAssistantSettingsService>();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 4, 9, 0, 0, TimeSpan.Zero));
    private readonly Guid _owner = Guid.NewGuid();
    private readonly AssistantHistoryOptions _history = new() { Enabled = true };
    private static readonly AssistantAnswerOutput Answer = new("A private response", "reported") { Provider = "Gateway" };

    public AssistantHistoryServiceTests()
    {
        _tenant.Current.Returns(TenantScope.SingleTenant);
        _user.UserId.Returns(_owner);
        _user.HasPermission(AppPermissions.Assistant.Use).Returns(true);
        _user.HasPermission(AppPermissions.Assistant.History).Returns(true);
        _settings.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(new AssistantStatusOutput(true, "one"));
    }

    public void Dispose() => _db.Dispose();

    private AssistantHistoryService Create(MyProjectDbContext? db = null, AssistantHistoryOptions? history = null,
        string url = "https://gateway.test", string protocol = "Anthropic")
    {
        var config = new AssistantOptions
        {
            Enabled = true,
            Providers = new()
            {
                ["Gateway"] = new AssistantDestination { BaseUrl = url, Protocol = protocol, Models = ["one", "two"] },
                ["Other"] = new AssistantDestination { BaseUrl = url, Protocol = protocol, Models = ["one"] }
            }
        };
        return new AssistantHistoryService(db ?? _db, _user, _tenant, _settings, Options.Create(history ?? _history),
            Options.Create(config), new AesGcmEncryptionService(
                Options.Create(new ExternalAuthOptions { EncryptionKey = new string('k', 32) }), "assistant-history-encryption"u8), _clock);
    }

    private static async Task<Guid> StartAsync(AssistantHistoryService service) =>
        (await service.CreateAsync(default)).Value.Summary.Id;

    private static async Task<AssistantHistoryContext> PrepareAsync(AssistantHistoryService service, Guid id) =>
        (await service.PrepareAsync(id, "Gateway", "one", false, default)).Value;

    private static async Task AddAsync(AssistantHistoryService service, Guid id, string question = "my private question",
        AssistantAnswerOutput? answer = null)
    {
        var context = await PrepareAsync(service, id);
        Assert.True((await service.AppendAsync(context, question, answer ?? Answer, default)).IsSuccess);
    }

    [Fact]
    public async Task Ask_ResumesOnlySelectedConversationAndSavesCompletedTurnsOnly()
    {
        var history = Create();
        var provider = new FakeAssistantProvider();
        _settings.IsTurnedOnAsync(Arg.Any<CancellationToken>()).Returns(true);
        _settings.ReserveAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>()).Returns(Result.Success());
        var service = new AssistantService(_settings, provider, _tenant, _clock, new CapturingLogger<AssistantService>(), history);
        var saved = new AssistantQuestionInput("First", "en", null)
        {
            Provider = "Gateway",
            Model = "one",
            ConversationId = await StartAsync(history)
        };
        var first = await service.AskAsync(saved, default);
        Assert.True(first.IsSuccess);
        Assert.Empty(Assert.Single(provider.Prompts).History);
        Assert.True((await service.AskAsync(saved with { Question = "Follow up" }, default)).IsSuccess);
        Assert.Equal(new AssistantTurn("First", first.Value.Answer), Assert.Single(provider.Prompts[1].History));
        Assert.True((await service.AskAsync(saved with { ConversationId = null, Question = "Temporary" }, default)).IsSuccess);
        Assert.Empty(provider.Prompts[2].History);
        provider.Result = Result<AssistantCompletion>.Failure(ErrorMessages.Assistant.ProviderFailed, ErrorType.DependencyFailed);
        Assert.True((await service.AskAsync(saved with { Question = "Failed" }, default)).IsFailure);
        var turns = (await history.GetAsync(saved.ConversationId.Value, default)).Value.Turns;
        Assert.Equal(["First", "Follow up"], turns.Select(x => x.Question));

        _user.UserId.Returns(Guid.NewGuid());
        Assert.Equal(ErrorType.NotFound, (await service.AskAsync(saved, default)).ErrorType);
        Assert.Equal(4, provider.Prompts.Count);
        await _settings.Received(4).ReserveAsync(Arg.Any<AssistantQuestionInput>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task HistoryOffByDefault_DoesNotLoadStatusOrWrite()
    {
        var service = Create(history: new AssistantHistoryOptions());

        Assert.Equal(ErrorType.NotFound, (await service.CreateAsync(default)).ErrorType);
        await _settings.DidNotReceive().GetStatusAsync(Arg.Any<CancellationToken>());
        Assert.Empty(_db.Set<AssistantConversation>());
    }

    [Theory]
    [InlineData(AppPermissions.Assistant.Use)]
    [InlineData(AppPermissions.Assistant.History)]
    public async Task RevokedPermission_BlocksAllAccessIncludingPendingTurn(string permission)
    {
        var service = Create();
        var id = await StartAsync(service);
        var context = await PrepareAsync(service, id);
        _user.HasPermission(permission).Returns(false);

        Assert.Equal(ErrorType.Forbidden, (await service.ListAsync(default)).ErrorType);
        Assert.Equal(ErrorType.Forbidden, (await service.CreateAsync(default)).ErrorType);
        Assert.Equal(ErrorType.Forbidden, (await service.GetAsync(id, default)).ErrorType);
        Assert.Equal(ErrorType.Forbidden, (await service.RenameAsync(id, "title", default)).ErrorType);
        Assert.Equal(ErrorType.Forbidden, (await service.DeleteAsync(id, default)).ErrorType);
        Assert.Equal(ErrorType.Forbidden, (await service.PrepareAsync(id, "Gateway", "one", false, default)).ErrorType);
        Assert.Equal(ErrorType.Forbidden, (await service.AppendAsync(context, "question", Answer, default)).ErrorType);
        Assert.Empty(_db.Set<AssistantExchange>());
    }

    [Fact]
    public Task WrongOwner_IsIndistinguishableFromMissingOnEveryOperation() =>
        AssertOwnerIsolationAsync(Create(), Create(), Guid.NewGuid());

    [PostgresFact]
    public async Task SeparatePostgresSessions_EnforceConversationOwnership()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var owner = database.CreateContext();
        var otherId = Guid.NewGuid();
        owner.Users.AddRange(
            new ApplicationUser { Id = _owner, UserName = "owner" },
            new ApplicationUser { Id = otherId, UserName = "other" });
        await owner.SaveChangesAsync();
        await using var other = database.CreateContext();
        await AssertOwnerIsolationAsync(Create(owner), Create(other), otherId);
    }

    private async Task AssertOwnerIsolationAsync(AssistantHistoryService service,
        AssistantHistoryService outsider, Guid otherId)
    {
        var id = await StartAsync(service);
        await AddAsync(service, id);
        var context = await PrepareAsync(service, id);
        _user.UserId.Returns(otherId);

        Assert.Empty((await outsider.ListAsync(default)).Value.Conversations);
        Assert.Equal(ErrorType.NotFound, (await outsider.GetAsync(id, default)).ErrorType);
        Assert.Equal(ErrorType.NotFound, (await outsider.RenameAsync(id, "new", default)).ErrorType);
        Assert.Equal(ErrorType.NotFound, (await outsider.DeleteAsync(id, default)).ErrorType);
        Assert.Equal(ErrorType.NotFound, (await outsider.PrepareAsync(id, "Gateway", "one", false, default)).ErrorType);
        Assert.Equal(ErrorType.NotFound, (await outsider.AppendAsync(context, "question", Answer, default)).ErrorType);
        _user.UserId.Returns(_owner);
        Assert.Single((await service.GetAsync(id, default)).Value.Turns);
    }

    [Fact]
    public async Task UntrustedScopesAndMissingIdentity_CannotReadOrWrite()
    {
        var service = Create();
        var id = await StartAsync(service);
        foreach (var scope in new[] { default, TenantScope.System, TenantScope.ForTenant(Guid.NewGuid()) })
        {
            _tenant.Current.Returns(scope);
            Assert.Equal(ErrorType.NotFound, (await service.GetAsync(id, default)).ErrorType);
            Assert.Equal(ErrorType.NotFound, (await service.CreateAsync(default)).ErrorType);
        }
        _tenant.Current.Returns(TenantScope.SingleTenant);
        _user.UserId.Returns((Guid?)null);
        Assert.Equal(ErrorType.NotFound, (await service.GetAsync(id, default)).ErrorType);
    }

    [Fact]
    public async Task SwitchOffBeforeAppend_DiscardsTheTurn()
    {
        var service = Create();
        var id = await StartAsync(service);
        var context = await PrepareAsync(service, id);
        _settings.GetStatusAsync(Arg.Any<CancellationToken>()).Returns(new AssistantStatusOutput(false, null));

        Assert.Equal(ErrorType.NotFound, (await service.AppendAsync(context, "question", Answer, default)).ErrorType);
        Assert.Equal(ErrorType.NotFound, (await service.ListAsync(default)).ErrorType);
        Assert.Empty(_db.Set<AssistantExchange>());
    }

    [Fact]
    public async Task StoredTitleAndTurns_AreEncryptedAndBoundToConversation()
    {
        var service = Create();
        var id = await StartAsync(service);
        await AddAsync(service, id);
        Assert.Equal("my private question", (await service.GetAsync(id, default)).Value.Summary.Title);
        Assert.True((await service.RenameAsync(id, "private title", default)).IsSuccess);
        Assert.Equal("private title", Assert.Single((await service.ListAsync(default)).Value.Conversations).Title);
        var details = (await service.GetAsync(id, default)).Value;
        Assert.Equal("one", details.Summary.Model);
        var turn = Assert.Single(details.Turns);
        Assert.Equal(Answer.Model, turn.Model);
        Assert.Equal(Answer.Answer, turn.Answer);

        var stored = await _db.Set<AssistantConversation>().AsNoTracking().SingleAsync();
        Assert.DoesNotContain("private title", stored.EncryptedMetadata);
        var encrypted = (await _db.Set<AssistantExchange>().AsNoTracking().SingleAsync()).EncryptedTurn;
        Assert.DoesNotContain("my private question", encrypted);
        Assert.DoesNotContain(Answer.Answer, encrypted);

        var second = await StartAsync(service);
        await AddAsync(service, second);
        var moved = await _db.Set<AssistantExchange>().SingleAsync(x => x.ConversationId == second);
        moved.EncryptedTurn = encrypted;
        await _db.SaveChangesAsync();
        Assert.Equal(ErrorType.NotFound, (await service.GetAsync(second, default)).ErrorType);
        Assert.Equal(ErrorType.NotFound, (await service.PrepareAsync(second, "Gateway", "one", false, default)).ErrorType);
    }

    [Fact]
    public async Task ExistingConversation_RejectsProviderModelUrlAndProtocolChanges()
    {
        var service = Create();
        var id = await StartAsync(service);
        await AddAsync(service, id);

        Assert.Equal(ErrorType.Conflict, (await service.PrepareAsync(id, "Gateway", "one", true, default)).ErrorType);
        Assert.Equal(ErrorType.Conflict, (await service.PrepareAsync(id, "Other", "one", false, default)).ErrorType);
        Assert.Equal(ErrorType.Conflict, (await service.PrepareAsync(id, "Gateway", "two", false, default)).ErrorType);
        Assert.Equal(ErrorType.Conflict, (await Create(url: "https://new.test").PrepareAsync(id, "Gateway", "one", false, default)).ErrorType);
        Assert.Equal(ErrorType.Conflict, (await Create(protocol: "OpenAI").PrepareAsync(id, "Gateway", "one", false, default)).ErrorType);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RenameDuringAnswer_PreservesLatestTitleAndOnlyAcceptsOnePendingTurn(bool firstTurn)
    {
        var service = Create();
        var id = await StartAsync(service);
        if (!firstTurn)
        {
            await AddAsync(service, id, "original");
        }
        var pending = await PrepareAsync(service, id);
        Assert.True((await service.RenameAsync(id, "draft", default)).IsSuccess);
        var competing = await PrepareAsync(service, id);
        Assert.True((await service.RenameAsync(id, "chosen title", default)).IsSuccess);

        Assert.True((await service.AppendAsync(pending, "follow up", Answer, default)).IsSuccess);
        Assert.Equal(ErrorType.Conflict, (await service.AppendAsync(competing, "stale", Answer, default)).ErrorType);
        var saved = (await service.GetAsync(id, default)).Value;
        Assert.Equal("chosen title", saved.Summary.Title);
        Assert.Equal(firstTurn ? 1 : 2, saved.Turns.Count);
        Assert.Equal("follow up", saved.Turns[^1].Question);
        Assert.Equal(ErrorType.Conflict, (await service.PrepareAsync(id, "Other", "one", false, default)).ErrorType);
    }

    [Fact]
    public async Task StaleOrDeletedConversation_CannotBeResurrectedByAnInFlightQuestion()
    {
        var service = Create();
        var id = await StartAsync(service);
        var stale = await PrepareAsync(service, id);
        await AddAsync(service, id);
        Assert.Equal(ErrorType.Conflict, (await service.AppendAsync(stale, "question", Answer, default)).ErrorType);
        var pending = await PrepareAsync(service, id);
        Assert.True((await service.DeleteAsync(id, default)).IsSuccess);
        Assert.Equal(ErrorType.Conflict, (await service.AppendAsync(pending, "question", Answer, default)).ErrorType);
        Assert.Empty((await service.ListAsync(default)).Value.Conversations);
    }

    [Fact]
    public async Task Context_IsBoundedAndOrderedWithoutTruncatingReopenedTurns()
    {
        var service = Create();
        var id = await StartAsync(service);
        for (var i = 0; i < 8; i++)
        {
            await AddAsync(service, id, $"Question {i}");
        }
        var context = await PrepareAsync(service, id);
        Assert.Equal(6, context.Turns.Count);
        Assert.Equal("Question 2", context.Turns[0].Question);
        Assert.Equal("Question 7", context.Turns[^1].Question);
        var large = Answer with { Answer = new string('a', 8_000) };
        await AddAsync(service, id, "Long 1", large);
        await AddAsync(service, id, "Long 2", large);
        Assert.Equal("Long 2", Assert.Single((await PrepareAsync(service, id)).Turns).Question);
        Assert.Equal(10, (await service.GetAsync(id, default)).Value.Turns.Count);
    }

    [Fact]
    public async Task Limits_RejectOverflowAndExpireInactiveConversationsEvenAfterRename()
    {
        var service = Create();
        var id = await StartAsync(service);
        for (var i = 1; i < AssistantHistoryService.MaxConversations; i++)
        {
            await StartAsync(service);
        }
        Assert.Equal(ErrorMessages.Assistant.HistoryLimit, (await service.CreateAsync(default)).Error);
        for (var i = 0; i < AssistantHistoryService.MaxTurns; i++)
        {
            await AddAsync(service, id);
        }
        Assert.Equal(ErrorMessages.Assistant.HistoryLimit, (await service.PrepareAsync(id, "Gateway", "one", false, default)).Error);
        _clock.Advance(TimeSpan.FromDays(29));
        Assert.True((await service.RenameAsync(id, "still expires", default)).IsSuccess);
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.Empty((await service.ListAsync(default)).Value.Conversations);
        Assert.Equal(ErrorType.NotFound, (await service.GetAsync(id, default)).ErrorType);
        await StartAsync(service);
    }

    [Fact]
    public async Task ReplayedRename_CannotRestoreAnEarlierContentVersion()
    {
        var service = Create();
        var id = await StartAsync(service);
        await AddAsync(service, id);
        var pending = await PrepareAsync(service, id);
        Assert.True((await service.RenameAsync(id, "old title", default)).IsSuccess);
        var old = (await _db.Set<AssistantConversation>().AsNoTracking().SingleAsync()).EncryptedMetadata;
        await AddAsync(service, id, "winner");

        var row = await _db.Set<AssistantConversation>().SingleAsync();
        row.EncryptedMetadata = old;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        Assert.Equal(ErrorType.Conflict, (await service.AppendAsync(pending, "stale", Answer, default)).ErrorType);
        Assert.Equal(2, await _db.Set<AssistantExchange>().CountAsync());
    }

    [Fact]
    public async Task EmptyMetadataReplay_CannotResetAnExistingProviderBinding()
    {
        var service = Create();
        var id = await StartAsync(service);
        var original = (await _db.Set<AssistantConversation>().AsNoTracking().SingleAsync()).EncryptedMetadata;
        await AddAsync(service, id);
        var row = await _db.Set<AssistantConversation>().SingleAsync();
        row.EncryptedMetadata = original;
        await _db.SaveChangesAsync();

        Assert.Equal(ErrorType.NotFound, (await service.PrepareAsync(id, "Other", "one", false, default)).ErrorType);
        _db.ChangeTracker.Clear();
        Assert.True((await service.DeleteAsync(id, default)).IsSuccess);
    }

    [PostgresFact]
    public async Task CompetingCreates_CannotTakeSameSlotAndExpiredSlotCanBeReused()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var winner = database.CreateContext();
        winner.Users.Add(new ApplicationUser { Id = _owner, UserName = "owner" });
        await winner.SaveChangesAsync();
        var first = Create(winner);
        var race = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<AssistantConversation>().Any(x => x.State == EntityState.Added),
            () => StartAsync(first));
        await using var loser = database.CreateContext(race);
        var second = Create(loser);
        Assert.Equal(ErrorType.Conflict, (await second.CreateAsync(default)).ErrorType);
        Assert.True(race.Ran);
        var saved = Assert.Single((await second.ListAsync(default)).Value.Conversations);
        await AddAsync(second, saved.Id);
        _clock.Advance(TimeSpan.FromDays(30));
        var id = await StartAsync(second);
        Assert.Equal(id, Assert.Single((await second.ListAsync(default)).Value.Conversations).Id);
        Assert.Empty(await loser.Set<AssistantExchange>().ToListAsync());
    }

    [PostgresFact]
    public async Task CompetingRenames_DoNotOverwriteTheWinningEdit()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var winnerDb = database.CreateContext();
        winnerDb.Users.Add(new ApplicationUser { Id = _owner, UserName = "owner" });
        await winnerDb.SaveChangesAsync();
        var winner = Create(winnerDb);
        var id = await StartAsync(winner);
        var race = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<AssistantConversation>().Any(x => x.State == EntityState.Modified),
            async () => Assert.True((await winner.RenameAsync(id, "winner", default)).IsSuccess));
        await using var loserDb = database.CreateContext(race);
        var result = await Create(loserDb).RenameAsync(id, "loser", default);

        Assert.True(race.Ran);
        Assert.Equal(ErrorType.Conflict, result.ErrorType);
        Assert.Equal("winner", (await winner.GetAsync(id, default)).Value.Summary.Title);
    }

    [PostgresFact]
    public async Task RenameDuringFinalSave_PreservesTitleAndAppendsExactlyOnce()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var editorDb = database.CreateContext();
        editorDb.Users.Add(new ApplicationUser { Id = _owner, UserName = "owner" });
        await editorDb.SaveChangesAsync();
        var editor = Create(editorDb);
        var id = await StartAsync(editor);
        var race = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<AssistantExchange>().Any(x => x.State == EntityState.Added),
            async () => Assert.True((await editor.RenameAsync(id, "edited", default)).IsSuccess));
        await using var senderDb = database.CreateContext(race);
        var sender = Create(senderDb);
        await AddAsync(sender, id, "in flight");

        Assert.True(race.Ran);
        var saved = (await editor.GetAsync(id, default)).Value;
        Assert.Equal("edited", saved.Summary.Title);
        Assert.Equal("in flight", Assert.Single(saved.Turns).Question);
    }

    [PostgresFact]
    public async Task CompetingTurnDuringSave_LeavesOnlyWinnersTurn()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var winner = database.CreateContext();
        winner.Users.Add(new ApplicationUser { Id = _owner, UserName = "owner" });
        await winner.SaveChangesAsync();
        var first = Create(winner);
        var id = await StartAsync(first);
        var race = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<AssistantExchange>().Any(x => x.State == EntityState.Added),
            () => AddAsync(first, id, "winner"));
        await using var loser = database.CreateContext(race);
        var second = Create(loser);
        var prepared = await PrepareAsync(second, id);
        var result = await second.AppendAsync(prepared, "loser", Answer, default);

        Assert.True(race.Ran);
        Assert.Equal(ErrorType.Conflict, result.ErrorType);
        Assert.Equal("winner", Assert.Single((await second.GetAsync(id, default)).Value.Turns).Question);
        Assert.Single(await loser.Set<AssistantExchange>().ToListAsync());
    }

    [PostgresFact]
    public async Task Cleanup_RequiresSystemScopeAndCascadesToTurnsAsDoesAccountDeletion()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var db = database.CreateContext();
        db.Users.Add(new ApplicationUser { Id = _owner, UserName = "owner" });
        await db.SaveChangesAsync();
        var service = Create(db);
        var first = await StartAsync(service);
        await AddAsync(service, first);
        _clock.Advance(TimeSpan.FromDays(30));
        var job = new AssistantHistoryCleanupJob(db, _tenant, Options.Create(_history), _clock);
        await Assert.ThrowsAsync<InvalidOperationException>(job.ExecuteAsync);
        _tenant.Current.Returns(TenantScope.System);
        // The legacy purge commits first. This superuser connection bypasses row security, so the workspace purge,
        // whose bare DELETE would empty every workspace's history, refuses to run.
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(job.ExecuteAsync);
        Assert.Contains("forced row security", refused.Message, StringComparison.Ordinal);
        Assert.Empty(await db.Set<AssistantExchange>().ToListAsync());
        Assert.Empty(await db.Set<AssistantConversation>().ToListAsync());
        _tenant.Current.Returns(TenantScope.SingleTenant);
        var second = await StartAsync(service);
        await AddAsync(service, second);
        db.Users.Remove(await db.Users.SingleAsync());
        await db.SaveChangesAsync();
        Assert.Empty(await db.Set<AssistantExchange>().ToListAsync());
        Assert.Empty(await db.Set<AssistantConversation>().ToListAsync());
    }
}
