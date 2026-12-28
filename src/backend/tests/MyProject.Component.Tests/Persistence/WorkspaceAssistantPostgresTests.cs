using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Features.Audit;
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
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Shared;
using Npgsql;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace MyProject.Component.Tests.Persistence;

/// <summary>One account, identical local IDs, different grants. Only external provider I/O is simulated.</summary>
public sealed class WorkspaceAssistantPostgresTests : IDisposable
{
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();
    private readonly Guid _user = Guid.NewGuid();
    private readonly Guid _session = Guid.NewGuid();
    private readonly Guid _member = Guid.NewGuid();
    private readonly Guid _role = Guid.NewGuid();
    private readonly Guid _key = Guid.NewGuid();
    private readonly Guid _cloudKey = Guid.NewGuid();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 27, 9, 0, 0, TimeSpan.Zero));
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly AesGcmEncryptionService _encryption = new(
        MsOptions.Create(new ExternalAuthOptions { EncryptionKey = new string('x', 32) }), "test-assistant"u8);
    private readonly AssistantWorkspaceKeyCodec _codec = new(new AesGcmEncryptionService(
        MsOptions.Create(new ExternalAuthOptions { EncryptionKey = new string('y', 32) }), "test-workspace-keys"u8));

    private static readonly AssistantQuestionInput Question = new("Help", "en", null) { Provider = "Default", Model = "basic" };

    public void Dispose() => _cache.Dispose();

    [PostgresFact]
    public async Task Dispatch_UsesOnlyLocalGrantsAndBudgets_EvenForAGlobalWildcard()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var (a, first) = await AssistantAsync(db, _a);
        var (b, second) = await AssistantAsync(db, _b);
        var status = await a.GetStatusAsync(default);
        Assert.True(status.IsAvailable);
        Assert.Contains("premium", status.PersonalModels!["Cloud"]);
        var restricted = await b.GetStatusAsync(default);
        Assert.True(restricted.IsAvailable);
        Assert.Empty(restricted.PersonalModels!);
        Assert.False(restricted.HistoryEnabled);
        Assert.False((await b.AskAsync(Question with { PersonalKeyRevision = _key }, default)).IsSuccess);
        Assert.False((await a.AskAsync(Question with { PersonalKeyRevision = Guid.NewGuid() }, default)).IsSuccess);
        Assert.False((await a.AskAsync(new AssistantQuestionInput("Help", "en", null), default)).IsSuccess);
        Assert.Empty(first.Keys);
        Assert.Empty(second.Keys);
        await using var admin = Admin(database);
        Assert.False(await admin.Set<AssistantUsage>().AnyAsync());
        Assert.False(await admin.Set<AssistantWorkspaceUsage>().AnyAsync());

        Assert.True((await a.AskAsync(Question with { PersonalKeyRevision = _key }, default)).IsSuccess);
        Assert.Equal("private", Assert.Single(first.Keys));
        var exhausted = await a.AskAsync(Question, default);
        Assert.Equal(ErrorMessages.Assistant.QuotaExceeded, exhausted.Error);
        Assert.Single(first.Keys);
        Assert.True((await b.AskAsync(Question, default)).IsSuccess);
        Assert.Equal("platform", Assert.Single(second.Keys));
        Assert.Equal(2, await admin.Set<AssistantUsage>().CountAsync(x => x.Requests == 2));
        Assert.Equal(4, await admin.Set<AssistantWorkspaceUsage>().CountAsync(x => x.Requests == 1));
        Assert.Equal(1, (await a.GetStatusAsync(default)).UserLimit);
    }

    [PostgresFact]
    public async Task TieredModel_RequiresOperatorOptInForPlatformBilling_EvenWithALocalGrant()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        var key = _encryption.Encrypt(JsonSerializer.Serialize(new
        {
            Provider = "Cloud",
            Destination = "https://example.invalid",
            Protocol = "Anthropic",
            Key = "paid"
        }));
        await admin.Set<AssistantSetting>().ExecuteUpdateAsync(set => set.SetProperty(x => x.Provider, "Cloud")
            .SetProperty(x => x.Model, "premium").SetProperty(x => x.Destination, "https://example.invalid")
            .SetProperty(x => x.EncryptedKey, key));
        await using var db = Runtime(database);
        var (restricted, provider) = await AssistantAsync(db, _a);
        var status = await restricted.GetStatusAsync(default);
        Assert.DoesNotContain("Cloud", status.Models!.Keys);
        Assert.Contains("premium", status.PersonalModels!["Cloud"]);
        var request = Question with { Provider = "Cloud", Model = "premium" };
        Assert.False((await restricted.AskAsync(request, default)).IsSuccess);
        Assert.Empty(provider.Keys);
        Assert.False(await admin.Set<AssistantUsage>().AnyAsync());
        var (enabled, paid) = await AssistantAsync(db, _a, allowTiered: true);
        Assert.Contains("premium", (await enabled.GetStatusAsync(default)).Models!["Cloud"]);
        Assert.True((await enabled.AskAsync(request, default)).IsSuccess);
        Assert.Equal("paid", Assert.Single(paid.Keys));
    }

    [PostgresTheory]
    [InlineData(null, 2)]
    [InlineData(1, 1)]
    [InlineData(0, 0)]
    public async Task MultipleWorkspaces_OperatorCeilingAppliesBeforeTheSharedBudget(int? ceiling, int expected)
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await admin.Set<AssistantSetting>().ExecuteUpdateAsync(set => set.SetProperty(x => x.DeploymentLimit, 4));
        await admin.Set<AssistantWorkspacePolicy>().ExecuteUpdateAsync(set => set.SetProperty(x => x.MemberLimit, 20));
        await using var db = Runtime(database);
        var (a, first) = await AssistantAsync(db, _a, ceiling);
        var (b, second) = await AssistantAsync(db, _b, ceiling);
        for (var i = 0; i < expected; i++)
        {
            Assert.False((await a.GetStatusAsync(default)).SharedLimitReached);
            Assert.True((await a.AskAsync(Question, default)).IsSuccess);
        }
        var status = await a.GetStatusAsync(default);
        Assert.Equal(_member, status.MembershipId);
        Assert.True(status.SharedLimitReached);
        Assert.Equal(ErrorMessages.Assistant.QuotaExceeded, (await a.AskAsync(Question, default)).Error);
        Assert.Equal(expected, first.Keys.Count);
        var receipts = await admin.Set<WorkspaceAuditEvent>().Where(e => e.TenantId == _a).ToListAsync();
        Assert.Equal(expected, receipts.Count);
        if (expected > 0)
        {
            Assert.Contains(receipts, x => x.Action == "assistant.usage.exhausted");
            Assert.False((await b.GetStatusAsync(default)).SharedLimitReached);
            Assert.True((await b.AskAsync(Question, default)).IsSuccess);
            Assert.Single(second.Keys);
        }
    }

    [PostgresTheory]
    [InlineData("workspace")]
    [InlineData("connection")]
    [InlineData("policy-off")]
    [InlineData("lock")]
    [InlineData("rejoin")]
    [InlineData("session")]
    [InlineData("membership")]
    [InlineData("permission")]
    [InlineData("tier")]
    [InlineData("disabled")]
    [InlineData("personal")]
    [InlineData("policy")]
    public async Task Stream_StopsBeforeNextDeliveryAfterRecheck_AndDoesNotChargeAgain(string change)
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        await using var admin = Admin(database);
        var (service, provider) = await AssistantAsync(db, _a);
        provider.BeforeLastChunk = async () =>
        {
            switch (change)
            {
                case "workspace":
                    await admin.Set<Workspace>().Where(w => w.Id == _a)
                        .ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, WorkspaceStatus.Suspended));
                    break;
                case "connection":
                    await admin.Set<AssistantSetting>().ExecuteUpdateAsync(s => s.SetProperty(x => x.ConnectionRevision, Guid.NewGuid()));
                    break;
                case "policy-off":
                    await admin.Set<AssistantWorkspacePolicy>().Where(p => p.TenantId == _a)
                        .ExecuteUpdateAsync(s => s.SetProperty(p => p.IsEnabled, false));
                    break;
                case "lock":
                    var receipt = Guid.NewGuid();
                    admin.Add(new AuditEvent { Id = receipt, Action = "Lock", CreatedAt = _clock.GetUtcNow().UtcDateTime });
                    admin.Add(new AdministrativeLock { UserId = _user, LockId = receipt });
                    await admin.SaveChangesAsync();
                    break;
                case "rejoin":
                    await admin.Set<WorkspaceMembership>().Where(m => m.TenantId == _a).ExecuteDeleteAsync();
                    var replacement = Guid.NewGuid();
                    admin.Add(new WorkspaceMembership { TenantId = _a, Id = replacement, UserId = _user, IsOwner = true });
                    admin.Add(new WorkspaceRoleAssignment { TenantId = _a, RoleId = _role, MembershipId = replacement });
                    await admin.SaveChangesAsync();
                    break;
                case "session":
                    await admin.Set<UserSession>().ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, _clock.GetUtcNow().UtcDateTime));
                    break;
                case "membership":
                    await admin.Set<WorkspaceMembership>().Where(m => m.TenantId == _a)
                        .ExecuteUpdateAsync(s => s.SetProperty(m => m.IsSuspended, true));
                    break;
                case "permission":
                    await admin.Set<WorkspaceRolePermission>().Where(p => p.TenantId == _a &&
                        p.Permission == AppPermissions.Assistant.PersonalKeys).ExecuteDeleteAsync();
                    break;
                case "tier":
                    await admin.Set<WorkspaceRolePermission>().Where(p => p.TenantId == _a &&
                        p.Permission == AppPermissions.Assistant.Premium).ExecuteDeleteAsync();
                    break;
                case "disabled":
                    await admin.Set<AssistantSetting>().ExecuteUpdateAsync(s => s.SetProperty(x => x.IsEnabled, false));
                    break;
                case "personal":
                    await admin.Set<AssistantPersonalKey>().ExecuteDeleteAsync();
                    break;
                case "policy":
                    await admin.Set<AssistantWorkspacePolicy>().Where(p => p.TenantId == _a)
                        .ExecuteUpdateAsync(s => s.SetProperty(p => p.Revision, Guid.NewGuid()));
                    break;
            }
            _clock.Advance(AssistantService.SwitchRecheckInterval);
        };
        var frames = new List<string>();
        var request = change == "tier"
            ? Question with { Provider = "Cloud", Model = "premium", PersonalKeyRevision = _cloudKey }
            : Question with { PersonalKeyRevision = _key };
        var result = await service.AskAsync(request, default,
            (text, _) => { frames.Add(text); return Task.CompletedTask; });
        Assert.False(result.IsSuccess);
        Assert.Equal("first", Assert.Single(frames));
        Assert.Single(provider.Keys);
        Assert.Equal(2, await admin.Set<AssistantWorkspaceUsage>().CountAsync(r => r.Requests == 1 && r.TenantId == _a));
        Assert.False(await admin.Set<AssistantWorkspaceUsage>().AnyAsync(r => r.TenantId == _b));
    }

    [PostgresFact]
    public async Task WorkspaceFunding_OverlappingWorkspacesOnOneProvider_UseOnlyTheirOwnKey()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        var first = await SealAsync(admin, _a, "Default", "workspace-a");
        var second = await SealAsync(admin, _b, "Default", "workspace-b");
        await GrantAsync(admin, AppPermissions.Assistant.WorkspaceKeys, _a, _b);
        await using var db = Runtime(database);
        var (a, paidA) = await AssistantAsync(db, _a, workspaceKeys: true);
        var (b, paidB) = await AssistantAsync(db, _b, workspaceKeys: true);
        var status = await a.GetStatusAsync(default);
        Assert.Equal(first, status.WorkspaceKeyRevisions!["Default"]);
        Assert.Contains("basic", status.WorkspaceModels!["Default"]);
        Assert.Equal(second, (await b.GetStatusAsync(default)).WorkspaceKeyRevisions!["Default"]);

        Assert.False((await a.AskAsync(Funded(AssistantFundingSource.Workspace, second), default)).IsSuccess);
        Assert.False((await b.AskAsync(Funded(AssistantFundingSource.Workspace, first), default)).IsSuccess);
        Assert.Empty(paidA.Keys);
        Assert.Empty(paidB.Keys);
        Assert.Empty(await FundingAsync(admin));

        Assert.True((await a.AskAsync(Funded(AssistantFundingSource.Workspace, first), default)).IsSuccess);
        Assert.True((await b.AskAsync(Funded(AssistantFundingSource.Workspace, second), default)).IsSuccess);
        Assert.Equal("workspace-a", Assert.Single(paidA.Keys));
        Assert.Equal("workspace-b", Assert.Single(paidB.Keys));
        Assert.Equal(new Dictionary<(Guid, string), int> { [(_a, "Workspace")] = 1, [(_b, "Workspace")] = 1 },
            await FundingAsync(admin));
    }

    [PostgresFact]
    public async Task PlatformKeyChangedOutsideDatabase_RejectsPreviousSelectionBeforeReservation()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        var (original, _) = await AssistantAsync(db, _a);
        var revision = (await original.GetStatusAsync(default)).PlatformKeyRevisions!["Default"];
        await using var writer = Admin(database);
        await writer.Set<AssistantSetting>().ExecuteUpdateAsync(s => s.SetProperty(x => x.ConnectionRevision, Guid.NewGuid()));
        Assert.Equal(revision, (await original.GetStatusAsync(default)).PlatformKeyRevisions!["Default"]);
        var (rotated, provider) = await AssistantAsync(db, _a, platformKey: "replacement");

        Assert.NotEqual(revision, (await rotated.GetStatusAsync(default)).PlatformKeyRevisions!["Default"]);
        Assert.False((await rotated.AskAsync(Funded(AssistantFundingSource.Platform, revision), default)).IsSuccess);
        Assert.Empty(provider.Keys);
        await using var admin = Admin(database);
        Assert.Empty(await FundingAsync(admin));
    }

    [PostgresFact]
    public async Task EveryPayer_UsesOnlyItsOwnCredential_AndMetersBySource()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await PrepareWorkspaceFundingAsync(admin);
        var workspaceKey = await SealAsync(admin, _a, "Default", "workspace-a");
        await GrantAsync(admin, AppPermissions.Assistant.WorkspaceKeys, _a);
        await using var db = Runtime(database);
        var (service, provider) = await AssistantAsync(db, _a, workspaceKeys: true);
        var platform = (await service.GetStatusAsync(default)).PlatformKeyRevisions!["Default"];

        foreach (var ambiguous in new[]
                 {
                     Funded(AssistantFundingSource.Personal, _key) with { PersonalKeyRevision = _key },
                     Question with { FundingSource = AssistantFundingSource.Workspace },
                     Question with { CredentialRevision = workspaceKey },
                     Funded(AssistantFundingSource.Workspace, Guid.Empty),
                     Funded((AssistantFundingSource)42, workspaceKey),
                     Funded(AssistantFundingSource.Platform, Guid.NewGuid()),
                     Funded(AssistantFundingSource.Platform, workspaceKey),
                     Funded(AssistantFundingSource.Personal, workspaceKey),
                     Funded(AssistantFundingSource.Workspace, _key)
                 })
        {
            Assert.False((await service.AskAsync(ambiguous, default)).IsSuccess);
        }
        Assert.Empty(provider.Keys);
        Assert.Empty(await FundingAsync(admin));

        foreach (var request in new[]
                 {
                     Question,
                     Funded(AssistantFundingSource.Platform, platform),
                     Funded(AssistantFundingSource.Workspace, workspaceKey),
                     Funded(AssistantFundingSource.Personal, _key),
                     Question with { PersonalKeyRevision = _key }
                 })
        {
            Assert.True((await service.AskAsync(request, default)).IsSuccess);
        }
        Assert.Equal(["platform", "platform", "workspace-a", "private", "private"], provider.Keys);
        Assert.Equal(new Dictionary<(Guid, string), int>
        {
            [(_a, "Platform")] = 2,
            [(_a, "Workspace")] = 1,
            [(_a, "Personal")] = 2
        }, await FundingAsync(admin));
        Assert.All(await admin.Set<AssistantWorkspaceUsage>().Where(x => x.TenantId == _a).ToListAsync(),
            x => Assert.Equal(5, x.Requests));
    }

    [PostgresTheory]
    [InlineData("missing")]
    [InlineData("rotated")]
    [InlineData("revoked")]
    [InlineData("corrupt")]
    [InlineData("foreign")]
    [InlineData("personal")]
    public async Task UnusableCredential_NeverFallsBackToAnotherPayer(string change)
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await PrepareWorkspaceFundingAsync(admin);
        var revision = await SealAsync(admin, _a, "Default", "workspace-a");
        await GrantAsync(admin, AppPermissions.Assistant.WorkspaceKeys, _a);
        var stolen = _codec.Seal(_b, "Default", revision, Settings().Catalog()["Default"], "workspace-b");
        _ = change switch
        {
            "rotated" => await admin.Database.ExecuteSqlAsync(
                $"""UPDATE auth."AssistantWorkspaceKeys" SET "Revision" = {Guid.NewGuid()} WHERE "TenantId" = {_a}"""),
            "revoked" => await admin.Database.ExecuteSqlAsync(
                $"""UPDATE auth."AssistantWorkspaceKeys" SET "EncryptedKey" = NULL WHERE "TenantId" = {_a}"""),
            "corrupt" => await admin.Database.ExecuteSqlAsync(
                $"""UPDATE auth."AssistantWorkspaceKeys" SET "EncryptedKey" = {"not-a-credential"} WHERE "TenantId" = {_a}"""),
            "foreign" => await admin.Database.ExecuteSqlAsync(
                $"""UPDATE auth."AssistantWorkspaceKeys" SET "EncryptedKey" = {stolen} WHERE "TenantId" = {_a}"""),
            _ => 0
        };
        await using var db = Runtime(database);
        var (service, provider) = await AssistantAsync(db, _a, workspaceKeys: true);
        var asked = change switch
        {
            "missing" => Funded(AssistantFundingSource.Workspace, Guid.NewGuid()),
            "personal" => Funded(AssistantFundingSource.Personal, Guid.NewGuid()),
            _ => Funded(AssistantFundingSource.Workspace, revision)
        };

        Assert.DoesNotContain(asked.CredentialRevision!.Value, (await service.GetStatusAsync(default)).WorkspaceKeyRevisions!.Values);
        var result = await service.AskAsync(asked, default);
        Assert.False(result.IsSuccess);
        Assert.NotEqual(ErrorMessages.Assistant.QuotaExceeded, result.Error);
        Assert.Empty(provider.Keys);
        Assert.Empty(await FundingAsync(admin));
        Assert.False(await admin.Set<AssistantUsage>().AnyAsync());
        Assert.False(await admin.Set<AssistantWorkspaceUsage>().AnyAsync());

        // The platform account was usable the whole time, so the refusal above was not a missing fallback.
        Assert.True((await service.AskAsync(Question, default)).IsSuccess);
        Assert.Equal("platform", Assert.Single(provider.Keys));
    }

    [PostgresTheory]
    [InlineData("option", false)]
    [InlineData("grant", false)]
    [InlineData("use", false)]
    [InlineData("tier", false)]
    [InlineData("tier-grant", false)]
    [InlineData("test-member", true)]
    [InlineData("test-platform", true)]
    [InlineData("test-personal", true)]
    public async Task WorkspaceFunding_WithoutEveryApproval_IsRefusedBeforeBilling(string missing, bool listed)
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await PrepareWorkspaceFundingAsync(admin, owner: missing is "test-platform" or "test-personal");
        var basic = await SealAsync(admin, _a, "Default", "workspace-a");
        var premium = await SealAsync(admin, _a, "Cloud", "workspace-cloud");
        if (missing != "grant")
        {
            await GrantAsync(admin, AppPermissions.Assistant.WorkspaceKeys, _a);
        }
        await using var db = Runtime(database);
        var (service, provider) = await AssistantAsync(db, _a, allowTiered: missing == "tier-grant",
            workspaceKeys: missing != "option");
        var revoked = missing switch
        {
            "use" => AppPermissions.Assistant.Use,
            "tier-grant" => AppPermissions.Assistant.Premium,
            _ => "none"
        };
        await admin.Set<WorkspaceRolePermission>().Where(p => p.TenantId == _a && p.Permission == revoked).ExecuteDeleteAsync();
        var platform = (await service.GetStatusAsync(default)).PlatformKeyRevisions?.GetValueOrDefault("Default") ?? Guid.NewGuid();
        var request = missing switch
        {
            "tier" or "tier-grant" => Funded(AssistantFundingSource.Workspace, premium, "Cloud", "premium"),
            "test-platform" => Funded(AssistantFundingSource.Platform, platform) with { IsWorkspaceKeyTest = true },
            "test-personal" => Funded(AssistantFundingSource.Personal, _key) with { IsWorkspaceKeyTest = true },
            "test-member" => Funded(AssistantFundingSource.Workspace, basic) with { IsWorkspaceKeyTest = true },
            _ => Funded(AssistantFundingSource.Workspace, basic)
        };

        var status = await service.GetStatusAsync(default);
        Assert.Equal(listed, (status.WorkspaceModels ?? []).ContainsKey(request.Provider!));
        Assert.False((await service.AskAsync(request, default)).IsSuccess);
        Assert.Empty(provider.Keys);
        Assert.Empty(await FundingAsync(admin));
        Assert.False(await admin.Set<AssistantUsage>().AnyAsync());
        Assert.False(await admin.Set<WorkspaceAuditEvent>().AnyAsync(e => e.Action == "assistant_key.test_reserved"));
    }

    [PostgresFact]
    public async Task WorkspaceFunding_TieredModel_NeedsTheSharedOptInAndTheTierGrant()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await PrepareWorkspaceFundingAsync(admin);
        var premium = await SealAsync(admin, _a, "Cloud", "workspace-cloud");
        await GrantAsync(admin, AppPermissions.Assistant.WorkspaceKeys, _a);
        await using var db = Runtime(database);
        var (service, provider) = await AssistantAsync(db, _a, allowTiered: true, workspaceKeys: true);
        var status = await service.GetStatusAsync(default);
        Assert.Contains("premium", status.WorkspaceModels!["Cloud"]);
        Assert.Contains("premium", status.PremiumModels!["Cloud"]);
        Assert.True((await service.AskAsync(Funded(AssistantFundingSource.Workspace, premium, "Cloud", "premium"), default)).IsSuccess);
        Assert.Equal("workspace-cloud", Assert.Single(provider.Keys));
        Assert.Equal(1, (await FundingAsync(admin))[(_a, "Workspace")]);
    }

    [PostgresFact]
    public async Task OwnerKeyTest_ChargesTheWorkspaceOnce_AndLeavesAReceipt()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await PrepareWorkspaceFundingAsync(admin, owner: true);
        var revision = await SealAsync(admin, _a, "Default", "workspace-a");
        await using var db = Runtime(database);
        var (service, provider) = await AssistantAsync(db, _a, workspaceKeys: true);
        var test = Funded(AssistantFundingSource.Workspace, revision) with { IsWorkspaceKeyTest = true };
        Assert.True((await service.AskAsync(test, default)).IsSuccess);
        Assert.Equal("workspace-a", Assert.Single(provider.Keys));
        Assert.Equal(new Dictionary<(Guid, string), int> { [(_a, "Workspace")] = 1 }, await FundingAsync(admin));
        Assert.Single(await admin.Set<WorkspaceAuditEvent>()
            .Where(e => e.TenantId == _a && e.Action == "assistant_key.test_reserved").ToListAsync());
    }

    [PostgresTheory]
    [InlineData("rotated")]
    [InlineData("revoked")]
    [InlineData("grant")]
    [InlineData("demoted")]
    [InlineData("tier")]
    public async Task WorkspaceFundedStream_StopsAfterCredentialOrGrantChange_AndDoesNotChargeAgain(string change)
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await PrepareWorkspaceFundingAsync(admin, owner: change == "demoted");
        var revision = await SealAsync(admin, _a, change == "tier" ? "Cloud" : "Default", "workspace-a");
        await GrantAsync(admin, AppPermissions.Assistant.WorkspaceKeys, _a);
        await using var db = Runtime(database);
        var (service, provider) = await AssistantAsync(db, _a, allowTiered: change == "tier", workspaceKeys: true);
        provider.BeforeLastChunk = async () =>
        {
            _ = change switch
            {
                "rotated" => await admin.Database.ExecuteSqlAsync(
                    $"""UPDATE auth."AssistantWorkspaceKeys" SET "Revision" = {Guid.NewGuid()} WHERE "TenantId" = {_a}"""),
                "revoked" => await admin.Database.ExecuteSqlAsync(
                    $"""UPDATE auth."AssistantWorkspaceKeys" SET "EncryptedKey" = NULL WHERE "TenantId" = {_a}"""),
                "grant" => await admin.Set<WorkspaceRolePermission>().Where(p => p.TenantId == _a
                    && p.Permission == AppPermissions.Assistant.WorkspaceKeys).ExecuteDeleteAsync(),
                "tier" => await admin.Set<WorkspaceRolePermission>().Where(p => p.TenantId == _a
                    && p.Permission == AppPermissions.Assistant.Premium).ExecuteDeleteAsync(),
                _ => await admin.Set<WorkspaceMembership>().Where(m => m.Id == _member && m.TenantId == _a)
                    .ExecuteUpdateAsync(s => s.SetProperty(m => m.IsOwner, false))
            };
            _clock.Advance(AssistantService.SwitchRecheckInterval);
        };
        var request = change switch
        {
            "tier" => Funded(AssistantFundingSource.Workspace, revision, "Cloud", "premium"),
            "demoted" => Funded(AssistantFundingSource.Workspace, revision) with { IsWorkspaceKeyTest = true },
            _ => Funded(AssistantFundingSource.Workspace, revision)
        };
        var frames = new List<string>();
        var result = await service.AskAsync(request, default, (text, _) => { frames.Add(text); return Task.CompletedTask; });
        Assert.False(result.IsSuccess);
        Assert.Equal("first", Assert.Single(frames));
        Assert.Equal("workspace-a", Assert.Single(provider.Keys));
        Assert.Equal(new Dictionary<(Guid, string), int> { [(_a, "Workspace")] = 1 }, await FundingAsync(admin));
    }

    [PostgresFact]
    public async Task LastMemberSlot_RacedByEveryPayer_AdmitsExactlyOne()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        var revision = await SealAsync(admin, _a, "Default", "workspace-a");
        await GrantAsync(admin, AppPermissions.Assistant.WorkspaceKeys, _a);
        var contexts = Enumerable.Range(0, 3).Select(_ => Runtime(database)).ToList();
        try
        {
            var services = new List<(AssistantService Service, Provider Provider)>();
            foreach (var context in contexts)
            {
                services.Add(await AssistantAsync(context, _a, workspaceKeys: true));
            }
            var platform = (await services[0].Service.GetStatusAsync(default)).PlatformKeyRevisions!["Default"];
            var requests = new[]
            {
                Funded(AssistantFundingSource.Platform, platform),
                Funded(AssistantFundingSource.Workspace, revision),
                Funded(AssistantFundingSource.Personal, _key)
            };
            var results = await Task.WhenAll(services.Select((x, i) => x.Service.AskAsync(requests[i], default)));

            Assert.Single(results, r => r.IsSuccess);
            Assert.All(results.Where(r => !r.IsSuccess), r => Assert.Contains(r.Error,
                new[] { ErrorMessages.Assistant.QuotaExceeded, ErrorMessages.Assistant.ReservationConflict }));
            Assert.Single(services.SelectMany(x => x.Provider.Keys));
            Assert.Equal(1, (await FundingAsync(admin)).Values.Sum());
            Assert.All(await admin.Set<AssistantWorkspaceUsage>().Where(x => x.TenantId == _a).ToListAsync(),
                x => Assert.Equal(1, x.Requests));
        }
        finally
        {
            foreach (var context in contexts)
            {
                await context.DisposeAsync();
            }
        }
    }

    [PostgresFact]
    public async Task RevokedAfterAdmission_DeniesStatusAndSendBeforeBilling()
    {
        await using var database = await SeedAsync();
        await using var db = Runtime(database);
        await using var admin = Admin(database);
        var (service, provider) = await AssistantAsync(db, _a);
        await admin.Set<WorkspaceRolePermission>().Where(p => p.TenantId == _a && p.Permission == AppPermissions.Assistant.Use)
            .ExecuteDeleteAsync();
        Assert.False((await service.GetStatusAsync(default)).IsAvailable);
        Assert.False((await service.AskAsync(Question, default)).IsSuccess);
        Assert.Empty(provider.Keys);
        Assert.False(await admin.Set<AssistantUsage>().AnyAsync());
    }

    private async Task<(AssistantService Service, Provider Provider)> AssistantAsync(
        MyProjectDbContext db, Guid id, int? ceiling = null, bool allowTiered = false, bool workspaceKeys = false, string platformKey = "platform")
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.Current.Returns(TenantScope.ForTenant(id));
        var caller = Substitute.For<IUserContext>();
        caller.UserId.Returns(_user);
        caller.HasPermission(Arg.Any<string>()).Returns(true);
        var admission = new WorkspaceAdmission();
        admission.Bind((await db.ReadWorkspaceAuthorityAsync(_user, tenant.Current))!);
        var context = new DefaultHttpContext();
        context.Features.Set(new ValidatedSession(_user, _session, HashHelper.Sha256("stamp")));
        var http = Substitute.For<IHttpContextAccessor>();
        http.HttpContext.Returns(context);
        var options = MsOptions.Create(Settings(ceiling, allowTiered, workspaceKeys, platformKey));
        var history = MsOptions.Create(new AssistantHistoryOptions { Enabled = true });
        var access = new WorkspaceAssistantAccess(db, tenant, admission, http, caller, _clock, options, history);
        var connection = new AssistantConnection();
        var audit = Substitute.For<IAuditService>();
        var keys = new AssistantPersonalKeyService(db, caller, tenant, http, options, _encryption, audit);
        var settings = new AssistantSettingsService(db, options, audit, _clock, connection, _encryption, _cache,
            tenant, NullLogger<AssistantSettingsService>.Instance, keys, workspace: access, workspaceKeys: _codec);
        var provider = new Provider(db, connection);
        return (new AssistantService(settings, provider, tenant, _clock, NullLogger<AssistantService>.Instance,
            workspace: access), provider);
    }

    private static AssistantOptions Settings(int? ceiling = null, bool allowTiered = false, bool workspaceKeys = false, string platformKey = "platform") => new()
    {
        Enabled = true,
        WorkspaceDailyLimit = ceiling,
        AllowSharedTieredModels = allowTiered,
        AllowPersonalKeys = true,
        AllowWorkspaceKeys = workspaceKeys,
        EncryptionKey = new string('k', 32),
        ApiKey = platformKey,
        Model = "basic",
        Providers = new()
        {
            ["Cloud"] = new AssistantDestination
            { BaseUrl = "https://example.invalid", Models = ["premium"], PremiumModels = ["premium"] }
        }
    };

    private static AssistantQuestionInput Funded(AssistantFundingSource source, Guid revision, string provider = "Default",
        string model = "basic") =>
        Question with { Provider = provider, Model = model, FundingSource = source, CredentialRevision = revision };

    private async Task<Guid> SealAsync(MyProjectDbContext admin, Guid tenant, string provider, string secret)
    {
        var revision = Guid.NewGuid();
        admin.Add(new AssistantWorkspaceKey
        {
            TenantId = tenant,
            Provider = provider,
            Revision = revision,
            EncryptedKey = _codec.Seal(tenant, provider, revision, Settings().Catalog()[provider], secret)
        });
        await admin.SaveChangesAsync();
        return revision;
    }

    private async Task GrantAsync(MyProjectDbContext admin, string permission, params Guid[] tenants)
    {
        foreach (var tenant in tenants)
        {
            admin.Add(new WorkspaceRolePermission { TenantId = tenant, RoleId = _role, Permission = permission });
        }
        await admin.SaveChangesAsync();
    }

    private async Task PrepareWorkspaceFundingAsync(MyProjectDbContext admin, bool owner = false)
    {
        await admin.Set<AssistantWorkspacePolicy>().ExecuteUpdateAsync(s => s.SetProperty(x => x.MemberLimit, 20));
        await admin.Set<WorkspaceMembership>().Where(m => m.Id == _member && m.TenantId == _a)
            .ExecuteUpdateAsync(s => s.SetProperty(m => m.IsOwner, owner));
    }

    private static async Task<Dictionary<(Guid, string), int>> FundingAsync(MyProjectDbContext admin) =>
        await admin.Set<AssistantFundingUsage>().AsNoTracking()
            .ToDictionaryAsync(x => (x.TenantId, x.Source), x => x.Requests);

    private sealed class Provider(MyProjectDbContext db, AssistantConnection connection) : IAssistantProvider
    {
        public List<string> Keys { get; } = [];
        public Func<Task>? BeforeLastChunk { get; set; }

        public async Task<Result<AssistantCompletion>> CompleteAsync(AssistantPrompt prompt, CancellationToken cancellationToken,
            Func<string, CancellationToken, Task>? onText = null)
        {
            Assert.Null(db.Database.CurrentTransaction);
            Assert.Contains("Workspace:", prompt.SystemPrompt, StringComparison.Ordinal);
            Assert.DoesNotContain("inspect jobs", prompt.SystemPrompt, StringComparison.Ordinal);
            Keys.Add(connection.Settings!.ApiKey);
            if (onText is not null && BeforeLastChunk is not null)
            {
                await onText("first", cancellationToken);
                await BeforeLastChunk();
                await onText("last", cancellationToken);
            }
            return Result<AssistantCompletion>.Success(new("answer", connection.Settings.Model));
        }
    }

    private async Task<PostgresRestrictedRoleDatabase> SeedAsync()
    {
        var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        try
        {
            await using var db = Admin(database);
            var now = _clock.GetUtcNow().UtcDateTime;
            var owner = Guid.NewGuid();
            db.AddRange(new ApplicationUser { Id = owner, UserName = "owner", EmailConfirmed = true, SecurityStamp = "stamp" },
                new ApplicationUser { Id = _user, UserName = "member", EmailConfirmed = true, SecurityStamp = "stamp" },
                new UserSession { Id = _session, UserId = _user, CreatedAt = now, ExpiresAt = now.AddHours(1), IsPersistent = false },
                new AssistantSetting { Id = AssistantSetting.SingletonId, IsEnabled = true, Revision = Guid.NewGuid(), ConnectionRevision = Guid.NewGuid(), UpdatedAt = now },
                new AssistantPersonalKey
                {
                    UserId = _user,
                    Provider = "Cloud",
                    Revision = _cloudKey,
                    EncryptedKey = _encryption.Encrypt(JsonSerializer.Serialize(new
                    {
                        Owner = _user,
                        Revision = _cloudKey,
                        Provider = "Cloud",
                        Destination = "https://example.invalid",
                        Protocol = "Anthropic",
                        Key = "premium-private"
                    }))
                },
                new AssistantPersonalKey
                {
                    UserId = _user,
                    Provider = "Default",
                    Revision = _key,
                    EncryptedKey = _encryption.Encrypt(JsonSerializer.Serialize(new
                    {
                        Owner = _user,
                        Revision = _key,
                        Provider = "Default",
                        Destination = new AssistantOptions().BaseUrl,
                        Protocol = "Anthropic",
                        Key = "private"
                    }))
                });
            db.Add(new WorkspaceInstallation { DefaultWorkspaceId = _a, Multiple = true });
            foreach (var id in new[] { _a, _b })
            {
                db.AddRange(new Workspace { Id = id, Name = "Team", Status = WorkspaceStatus.Active },
                    new WorkspaceMembership { TenantId = id, Id = Guid.NewGuid(), UserId = owner, IsOwner = true },
                new WorkspaceMembership { TenantId = id, Id = _member, UserId = _user },
                    new WorkspaceRole { TenantId = id, Id = _role, Rank = 5, Name = "Staff", NormalizedName = "STAFF" },
                    new WorkspaceRoleAssignment { TenantId = id, RoleId = _role, MembershipId = _member },
                    new WorkspaceRolePermission { TenantId = id, RoleId = _role, Permission = AppPermissions.Assistant.Use });
            }
            db.Add(new AssistantWorkspacePolicy
            {
                TenantId = _a,
                Revision = Guid.NewGuid(),
                PersonalKeysEnabled = true,
                IsEnabled = true,
                HistoryEnabled = true,
                MemberLimit = 1,
                WorkspaceLimit = 20
            });
            foreach (var permission in new[] { AppPermissions.Assistant.Premium, AppPermissions.Assistant.PersonalKeys,
                         AppPermissions.Assistant.History })
            {
                db.Add(new WorkspaceRolePermission { TenantId = _a, RoleId = _role, Permission = permission });
            }
            await db.SaveChangesAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    private static MyProjectDbContext Admin(PostgresRestrictedRoleDatabase database) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(new NpgsqlConnectionStringBuilder(database.AdminConnectionString)
        { SearchPath = PostgresRestrictedRoleDatabase.Schema }.ConnectionString).Options);

    private static MyProjectDbContext Runtime(PostgresRestrictedRoleDatabase database) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(database.CreateRuntimeDataSource(
            builder => builder.SearchPath = PostgresRestrictedRoleDatabase.Schema),
            o => o.EnableRetryOnFailure()).Options);
}
