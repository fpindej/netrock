using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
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
using MyProject.Shared;
using Npgsql;
using MsOptions = Microsoft.Extensions.Options.Options;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// The operator's saved connections as a workspace member reaches them: which credential a reservation binds, when it
/// refuses before charging, and which configuration changes stop an answer in flight. Runs as the restricted runtime
/// login under row security. The operator configures through a separate administrative connection.
/// </summary>
public sealed class WorkspaceAssistantConnectionPostgresTests : IDisposable
{
    private const string Environment = "environment-only";

    private readonly Guid _tenant = Guid.NewGuid();
    private readonly Guid _user = Guid.NewGuid();
    private readonly Guid _session = Guid.NewGuid();
    private readonly Guid _member = Guid.NewGuid();
    private readonly Guid _role = Guid.NewGuid();
    private readonly Guid _operator = Guid.NewGuid();
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 27, 9, 0, 0, TimeSpan.Zero));
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    private readonly IAuditService _audit = Substitute.For<IAuditService>();
    private readonly AesGcmEncryptionService _encryption = new(
        MsOptions.Create(new ExternalAuthOptions { EncryptionKey = new string('x', 32) }), "test-assistant"u8);

    public void Dispose() => _cache.Dispose();

    private static AssistantOptions MultiProvider(bool sharedTiered = false) => new()
    {
        Enabled = true,
        AllowPersonalKeys = true,
        AllowSharedTieredModels = sharedTiered,
        ApiKey = Environment,
        Model = "standard",
        Providers = new()
        {
            ["Gateway"] = new AssistantDestination
            {
                BaseUrl = "https://gateway.test",
                Protocol = "OpenAI",
                Models = ["standard", "premium", "restricted", "both"],
                PremiumModels = ["premium", "both"],
                RestrictedModels = ["restricted", "both"]
            }
        }
    };

    private static AssistantQuestionInput Question(string provider, string model) =>
        new("Help", "en", null) { Provider = provider, Model = model };

    private sealed record Member(AssistantSettingsService Settings, AssistantConnection Connection,
        ITenantContext Tenant, WorkspaceAssistantAccess Access, WorkspaceAssistantHistoryService History);

    /// <summary>A member's reservation path, built the way the request pipeline admits it.</summary>
    private async Task<Member> MemberAsync(MyProjectDbContext db, AssistantOptions options, bool history = false)
    {
        var tenant = Substitute.For<ITenantContext>();
        tenant.Current.Returns(TenantScope.ForTenant(_tenant));
        var caller = Substitute.For<IUserContext>();
        caller.UserId.Returns(_user);
        var admission = new WorkspaceAdmission();
        admission.Bind((await db.ReadWorkspaceAuthorityAsync(_user, tenant.Current))!);
        var context = new DefaultHttpContext();
        context.Features.Set(new ValidatedSession(_user, _session, HashHelper.Sha256("stamp")));
        // A substitute, not HttpContextAccessor, whose async-local context would not outlive this method.
        var http = Substitute.For<IHttpContextAccessor>();
        http.HttpContext.Returns(context);
        var wrapped = MsOptions.Create(options);
        var saved = MsOptions.Create(new AssistantHistoryOptions { Enabled = history });
        var access = new WorkspaceAssistantAccess(db, tenant, admission, http, caller, _clock, wrapped, saved);
        var connection = new AssistantConnection();
        var keys = new AssistantPersonalKeyService(db, caller, tenant, http, wrapped, _encryption, _audit, access);
        return new(new AssistantSettingsService(db, wrapped, _audit, _clock, connection, _encryption, _cache, tenant,
            NullLogger<AssistantSettingsService>.Instance, keys, access), connection, tenant, access,
            new WorkspaceAssistantHistoryService(db, access, saved, wrapped, _encryption, _clock));
    }

    /// <summary>The operator's settings service outside any tenant scope, on the administrative connection.</summary>
    private AssistantSettingsService Operator(MyProjectDbContext admin, AssistantOptions options) =>
        new(admin, MsOptions.Create(options), _audit, _clock, new AssistantConnection(), _encryption, _cache,
            Substitute.For<ITenantContext>(), NullLogger<AssistantSettingsService>.Instance);

    private async Task ConfigureAsync(MyProjectDbContext admin, AssistantOptions options,
        Func<Guid, AssistantConfigurationInput> input)
    {
        var sut = Operator(admin, options);
        var revision = (await sut.GetAsync(default)).Configuration!.Revision;
        Assert.True((await sut.ConfigureAsync(_operator, input(revision), default)).IsSuccess);
        admin.ChangeTracker.Clear();
    }

    private async Task SelectAsync(MyProjectDbContext admin, AssistantOptions options, string provider, string model,
        string? key = null)
    {
        await ConfigureAsync(admin, options, revision => new AssistantConfigurationInput { Provider = provider, Model = model, Revision = revision });
        if (key is not null)
        {
            await ConfigureAsync(admin, options, revision => new AssistantConfigurationInput { ApiKey = key, Revision = revision });
        }
    }

    private static async Task<int> ChargedAsync(MyProjectDbContext admin) =>
        await admin.Set<AssistantUsage>().Where(x => x.Id == Guid.Empty).Select(x => x.Requests).SingleOrDefaultAsync();

    [PostgresFact]
    public async Task SharedCredential_RotateRevokeAndRestore_NeverFallsBackToTheEnvironmentKey()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await using var db = Runtime(database);
        var options = MultiProvider();
        var member = await MemberAsync(db, options);
        var request = Question("Default", "standard");
        var first = await member.Settings.ReserveAsync(request, default);
        Assert.True(first.IsSuccess, first.Error?.ToString());
        Assert.Equal(Environment, member.Connection.Settings?.ApiKey);

        const string rotated = "dummy-rotation-key";
        await ConfigureAsync(admin, options, revision => new AssistantConfigurationInput { ApiKey = rotated, Revision = revision });
        var row = await admin.Set<AssistantSetting>().AsNoTracking().SingleAsync();
        Assert.DoesNotContain(rotated, row.EncryptedKey!, StringComparison.Ordinal);
        // A reserved answer on the replaced credential stops at its next check.
        Assert.False(await member.Settings.IsTurnedOnAsync(default));
        Assert.True((await member.Settings.ReserveAsync(request, default)).IsSuccess);
        Assert.Equal(rotated, member.Connection.Settings?.ApiKey);

        await ConfigureAsync(admin, options, revision => new AssistantConfigurationInput { Revoke = true, Revision = revision });
        Assert.False(await member.Settings.IsTurnedOnAsync(default));
        Assert.Equal(ErrorMessages.Assistant.NotAvailable, (await member.Settings.ReserveAsync(request, default)).Error);
        Assert.Null(member.Connection.Settings);
        // With no usable shared credential left, the status offers no model at all.
        Assert.Null((await member.Settings.GetStatusAsync(default)).Models);
        Assert.Equal(2, await ChargedAsync(admin));

        await ConfigureAsync(admin, options, revision => new AssistantConfigurationInput { UseEnvironmentKey = true, Revision = revision });
        Assert.True((await member.Settings.ReserveAsync(request, default)).IsSuccess);
        Assert.Equal(Environment, member.Connection.Settings?.ApiKey);
        foreach (var call in _audit.ReceivedCalls())
        {
            Assert.DoesNotContain(rotated, call.GetArguments()[4]?.ToString() ?? string.Empty, StringComparison.Ordinal);
        }
    }

    [PostgresFact]
    public async Task ProviderCredentials_StayIndependent_AndARevocationSurvivesDefaultChanges()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await using var db = Runtime(database);
        var options = MultiProvider();
        await SelectAsync(admin, options, "Default", "standard", "operator-override");
        await SelectAsync(admin, options, "Gateway", "standard", "gateway-secret");
        var stored = await admin.Set<AssistantSetting>().AsNoTracking().SingleAsync();
        Assert.DoesNotContain("operator-override", stored.OtherConnections!, StringComparison.Ordinal);
        Assert.DoesNotContain("gateway-secret", stored.EncryptedKey!, StringComparison.Ordinal);
        var member = await MemberAsync(db, options);
        var status = await member.Settings.GetStatusAsync(default);
        Assert.Equal("Gateway", status.Provider);
        Assert.Equal(["Default", "Gateway"], status.Models!.Keys.Order(StringComparer.Ordinal));

        Assert.True((await member.Settings.ReserveAsync(Question("Default", "standard"), default)).IsSuccess);
        Assert.Equal("operator-override", member.Connection.Settings?.ApiKey);
        await SelectAsync(admin, options, "Default", "standard");
        Assert.True((await member.Settings.ReserveAsync(Question("Gateway", "standard"), default)).IsSuccess);
        Assert.Equal(("gateway-secret", "Gateway", "OpenAI"),
            (member.Connection.Settings?.ApiKey, member.Connection.Provider, member.Connection.Settings?.Protocol));

        // Revoke Default, then move the default away and back. The tombstone keeps the environment key out.
        await ConfigureAsync(admin, options, revision => new AssistantConfigurationInput { Revoke = true, Revision = revision });
        await SelectAsync(admin, options, "Gateway", "standard");
        await SelectAsync(admin, options, "Default", "standard");
        var after = await member.Settings.GetStatusAsync(default);
        Assert.Equal("Gateway", after.Provider);
        Assert.DoesNotContain("Default", after.Models!.Keys);
        Assert.True((await Operator(admin, options).GetAsync(default)).Configuration!.CanRestoreEnvironmentKey);
        Assert.Equal(ErrorMessages.Assistant.NotAvailable,
            (await member.Settings.ReserveAsync(Question("Default", "standard"), default)).Error);
        Assert.Null(member.Connection.Settings);
        Assert.True((await member.Settings.ReserveAsync(Question("Gateway", "standard"), default)).IsSuccess);
        Assert.Equal("gateway-secret", member.Connection.Settings?.ApiKey);
        Assert.Equal(3, (await member.Settings.GetStatusAsync(default)).UsedToday);
    }

    [PostgresTheory]
    [InlineData("https://changed.test", "OpenAI")]
    [InlineData("https://gateway.test", "Anthropic")]
    public async Task RetainedKey_ChangedDestinationOrProtocol_InvalidatesCachedStatusAndReservation(string url, string protocol)
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await using var db = Runtime(database);
        var options = MultiProvider();
        await SelectAsync(admin, options, "Gateway", "standard", "gateway-secret");
        await SelectAsync(admin, options, "Default", "standard");
        var member = await MemberAsync(db, options);
        Assert.Contains("Gateway", (await member.Settings.GetStatusAsync(default)).Models!.Keys);

        options.Providers["Gateway"] = new AssistantDestination { BaseUrl = url, Protocol = protocol, Models = ["standard"] };

        Assert.DoesNotContain("Gateway", (await member.Settings.GetStatusAsync(default)).Models!.Keys);
        Assert.Equal(ErrorMessages.Assistant.NotAvailable,
            (await member.Settings.ReserveAsync(Question("Gateway", "standard"), default)).Error);
        Assert.Null(member.Connection.Settings);
        Assert.False(await admin.Set<AssistantUsage>().AnyAsync());
    }

    [PostgresFact]
    public async Task CopiedCiphertext_CannotBeUsedByAnotherProvider()
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await using var db = Runtime(database);
        var options = new AssistantOptions
        {
            Enabled = true,
            Model = "m",
            Providers = new() { ["Other"] = new AssistantDestination { BaseUrl = "https://gateway.test", Models = ["m"] } }
        };
        await ConfigureAsync(admin, options, revision => new AssistantConfigurationInput { ApiKey = "dummy", Revision = revision });
        await admin.Set<AssistantSetting>().ExecuteUpdateAsync(s => s.SetProperty(x => x.Provider, "Other")
            .SetProperty(x => x.Destination, "https://gateway.test"));
        var member = await MemberAsync(db, options);

        Assert.False((await member.Settings.GetStatusAsync(default)).IsAvailable);
        Assert.False((await member.Settings.ReserveAsync(Question("Other", "m"), default)).IsSuccess);
        Assert.False(await admin.Set<AssistantUsage>().AnyAsync());
    }

    [PostgresTheory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ModelGrants_FilterBothCatalogs_AndBlockDirectReservationsBeforeCharging(bool premium, bool restricted)
    {
        var grants = new List<string> { AppPermissions.Assistant.PersonalKeys };
        if (premium) grants.Add(AppPermissions.Assistant.Premium);
        if (restricted) grants.Add(AppPermissions.Assistant.Restricted);
        await using var database = await SeedAsync([.. grants]);
        await using var admin = Admin(database);
        await using var db = Runtime(database);
        var options = MultiProvider(sharedTiered: true);
        await SelectAsync(admin, options, "Gateway", "both", "gateway-key");
        var member = await MemberAsync(db, options);

        var status = await member.Settings.GetStatusAsync(default);
        var allowed = new List<string> { "standard" };
        if (premium) allowed.Add("premium");
        if (restricted) allowed.Add("restricted");
        if (premium && restricted) allowed.Add("both");
        Assert.Equal(allowed, status.Models!["Gateway"]);
        Assert.Equal(allowed, status.PersonalModels!["Gateway"]);
        Assert.Equal(premium && restricted ? "both" : "standard", status.Model);

        foreach (var model in new[] { "standard", "premium", "restricted", "both", "STANDARD", "unknown" }.Except(allowed))
        {
            Assert.Equal(ErrorMessages.Assistant.NotAvailable,
                (await member.Settings.ReserveAsync(Question("Gateway", model), default)).Error);
            Assert.Null(member.Connection.Settings);
        }
        Assert.False(await admin.Set<AssistantUsage>().AnyAsync());

        foreach (var model in allowed)
        {
            Assert.True((await member.Settings.ReserveAsync(Question("Gateway", model), default)).IsSuccess);
            Assert.Equal(model, member.Connection.Settings?.Model);
            Assert.Equal("OpenAI", member.Connection.Settings?.Protocol);
        }
        Assert.Equal(allowed.Count, (await member.Settings.GetStatusAsync(default)).UsedToday);
        Assert.Equal(allowed.Count, (await Operator(admin, options).GetAsync(default)).Configuration!.UsedToday);
    }

    [PostgresTheory]
    [InlineData("owner")]
    [InlineData("provider")]
    [InlineData("revision")]
    [InlineData("destination")]
    [InlineData("protocol")]
    [InlineData("encryption")]
    public async Task UnboundPersonalCredential_NeverFallsBackOrCharges(string change)
    {
        var revision = Guid.NewGuid();
        await using var database = await SeedAsync([AppPermissions.Assistant.PersonalKeys], revision);
        await using var admin = Admin(database);
        await using var db = Runtime(database);
        var options = new AssistantOptions { Enabled = true, AllowPersonalKeys = true, Model = "standard", ApiKey = Environment };
        var member = await MemberAsync(db, options);
        var row = await admin.Set<AssistantPersonalKey>().SingleAsync();
        row.EncryptedKey = change == "encryption" ? "invalid" : _encryption.Encrypt(JsonSerializer.Serialize(new
        {
            Owner = change == "owner" ? Guid.NewGuid() : _user,
            Revision = change == "revision" ? Guid.NewGuid() : revision,
            Provider = change == "provider" ? "Other" : "Default",
            Destination = change == "destination" ? "https://other.invalid" : options.BaseUrl,
            Protocol = change == "protocol" ? "OpenAI" : "Anthropic",
            Key = "private-key"
        }));
        await admin.SaveChangesAsync();

        var request = Question("Default", "standard") with { PersonalKeyRevision = revision };
        Assert.Equal(ErrorMessages.Assistant.NotAvailable, (await member.Settings.ReserveAsync(request, default)).Error);
        Assert.Null(member.Connection.Settings);
        Assert.False(await admin.Set<AssistantUsage>().AnyAsync());
        Assert.False(await admin.Set<AssistantWorkspaceUsage>().AnyAsync());
    }

    [PostgresFact]
    public async Task PersonalKeysSwitch_RapidOffOn_StopsTheAnswerInFlight_AndKeepsTheKey()
    {
        var revision = Guid.NewGuid();
        await using var database = await SeedAsync([AppPermissions.Assistant.PersonalKeys], revision);
        await using var admin = Admin(database);
        await using var db = Runtime(database);
        var options = new AssistantOptions { Enabled = true, AllowPersonalKeys = true, Model = "standard" };
        var member = await MemberAsync(db, options);
        var request = Question("Default", "standard") with { PersonalKeyRevision = revision };
        Assert.True((await member.Settings.ReserveAsync(request, default)).IsSuccess);
        Assert.Equal("private-key", member.Connection.Settings?.ApiKey);
        Assert.True(await member.Settings.IsTurnedOnAsync(default));

        await ConfigureAsync(admin, options, revision => new AssistantConfigurationInput { PersonalKeysEnabled = false, Revision = revision });
        Assert.False(await member.Settings.IsTurnedOnAsync(default));
        Assert.Equal(ErrorMessages.Assistant.NotAvailable, (await member.Settings.ReserveAsync(request, default)).Error);
        Assert.False((await member.Settings.GetStatusAsync(default)).IsAvailable);
        Assert.Single(await admin.Set<AssistantPersonalKey>().ToListAsync());

        // Turning it back on never revives the earlier reservation.
        await ConfigureAsync(admin, options, revision => new AssistantConfigurationInput { PersonalKeysEnabled = true, Revision = revision });
        Assert.False(await member.Settings.IsTurnedOnAsync(default));
        Assert.True((await member.Settings.ReserveAsync(request, default)).IsSuccess);
        Assert.True(await member.Settings.IsTurnedOnAsync(default));

        var audits = _audit.ReceivedCalls()
            .Where(call => Equals(call.GetArguments()[0], AuditActions.AdminConfigureAssistant))
            .Select(call => call.GetArguments()[4]?.ToString() ?? string.Empty).ToList();
        Assert.Equal(2, audits.Count);
        Assert.Contains("\"personalKeys\":\"disabled\"", audits[0], StringComparison.Ordinal);
        Assert.Contains("\"personalKeys\":\"enabled\"", audits[1], StringComparison.Ordinal);
        Assert.All(audits, metadata => Assert.DoesNotContain("private-key", metadata, StringComparison.Ordinal));
    }

    [PostgresTheory]
    [InlineData(false, false)]
    [InlineData(null, false)]
    public async Task PersonalKeysSwitch_StoredOnNeverOverridesServerPolicy(bool? allow, bool optIn)
    {
        var revision = Guid.NewGuid();
        await using var database = await SeedAsync([AppPermissions.Assistant.PersonalKeys], revision);
        await using var admin = Admin(database);
        await using var db = Runtime(database);
        await admin.Set<AssistantSetting>().ExecuteUpdateAsync(s => s.SetProperty(x => x.PersonalKeysEnabled, true));
        var options = new AssistantOptions { Enabled = true, AllowPersonalKeys = allow, AllowPersonalKeyOptIn = optIn, Model = "standard" };
        var member = await MemberAsync(db, options);

        Assert.False((await member.Settings.GetStatusAsync(default)).IsAvailable);
        Assert.Equal(ErrorMessages.Assistant.NotAvailable, (await member.Settings.ReserveAsync(
            Question("Default", "standard") with { PersonalKeyRevision = revision }, default)).Error);
        Assert.Null(member.Connection.Settings);
        Assert.False(await admin.Set<AssistantUsage>().AnyAsync());
    }

    /// <summary>
    /// The member's whole question path over the real router and SDK adapters. Only the network is replaced by
    /// an in-process handler that receives the approved request and returns synthetic SSE.
    /// </summary>
    private AssistantService Ask(Member member, HttpMessageHandler network)
    {
        var anthropic = new AnthropicMessagesProvider(new HttpClient(new ProviderResponseLimitHandler { InnerHandler = network }),
            member.Connection, _clock, NullLogger<AnthropicMessagesProvider>.Instance);
        var openAi = new OpenAiChatProvider(new HttpClient(new ProviderResponseLimitHandler(rejectEof: true) { InnerHandler = network }),
            member.Connection, _clock, NullLogger<OpenAiChatProvider>.Instance);
        return new AssistantService(member.Settings, new AssistantProviderRouter(member.Connection, anthropic, openAi),
            member.Tenant, _clock, NullLogger<AssistantService>.Instance, member.History, member.Access);
    }

    private static string AnthropicEvent(object data) =>
        $"event: {JsonSerializer.SerializeToElement(data).GetProperty("type").GetString()}\ndata: {JsonSerializer.Serialize(data)}\n\n";

    private static string OpenAiChunk(string? content, string? finish) =>
        $"data: {JsonSerializer.Serialize(new { choices = new[] { new { index = 0, delta = new { content }, finish_reason = finish } } })}\n\n";

    private static string SyntheticAnswer(string protocol, string first, string second) => protocol == "OpenAI"
        ? OpenAiChunk(first, null) + OpenAiChunk(second, "stop") + "data: [DONE]\n\n"
        : AnthropicEvent(new { type = "message_start", message = new { model = "standard", usage = new { input_tokens = 1 } } })
            + AnthropicEvent(new { type = "content_block_start", index = 0, content_block = new { type = "text", text = "" } })
            + AnthropicEvent(new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = first } })
            + AnthropicEvent(new { type = "content_block_delta", index = 0, delta = new { type = "text_delta", text = second } })
            + AnthropicEvent(new { type = "content_block_stop", index = 0 })
            + AnthropicEvent(new { type = "message_delta", delta = new { stop_reason = "end_turn" }, usage = new { output_tokens = 2 } })
            + AnthropicEvent(new { type = "message_stop" });

    /// <summary>
    /// Synthetic provider endpoint. Records the destination and model it was sent, runs a change while the billed
    /// request is in flight, then answers. Never forwards anything.
    /// </summary>
    private sealed class SyntheticProvider(string body, Func<HttpRequestMessage, Task> during) : HttpMessageHandler
    {
        private int _calls;

        public int Calls => _calls;
        public Uri? Destination { get; private set; }
        public string? Model { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            Destination = request.RequestUri;
            using (var sent = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(ct)))
            {
                Model = sent.RootElement.GetProperty("model").GetString();
            }
            await during(request);
            return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "text/event-stream")
            };
        }
    }

    [PostgresTheory]
    [InlineData("Anthropic", "none")]
    [InlineData("OpenAI", "none")]
    [InlineData("Anthropic", "revoke")]
    [InlineData("OpenAI", "revoke")]
    [InlineData("Anthropic", "scope")]
    [InlineData("OpenAI", "scope")]
    public async Task Ask_RealAdapter_ConsumesTheKey_AndStillRechecksRevocationScopeAndBilling(string protocol, string change)
    {
        await using var database = await SeedAsync();
        await using var admin = Admin(database);
        await using var db = Runtime(database);
        var options = MultiProvider();
        var (provider, key) = protocol == "OpenAI" ? ("Gateway", "gateway-secret") : ("Default", Environment);
        if (protocol == "OpenAI")
        {
            await SelectAsync(admin, options, "Gateway", "standard", key);
        }
        var member = await MemberAsync(db, options);
        var network = new SyntheticProvider(SyntheticAnswer(protocol, "Open ", "Settings."), async request =>
        {
            // The reserved secret reached the approved destination, and the scoped copy is already released.
            Assert.True(request.Headers.Authorization?.Parameter == key
                || (request.Headers.TryGetValues("x-api-key", out var sent) && sent.Single() == key));
            Assert.Null(member.Connection.Settings);
            if (change == "revoke")
            {
                await ConfigureAsync(admin, options, revision => new AssistantConfigurationInput { Revoke = true, Revision = revision });
            }
            else if (change == "scope")
            {
                await admin.Set<WorkspaceRolePermission>().Where(p => p.Permission == AppPermissions.Assistant.Use).ExecuteDeleteAsync();
            }
            // Past the recheck interval, so both the watcher and the delivery gate read the live grant again.
            _clock.Advance(AssistantService.SwitchRecheckInterval * 2);
        });
        var delivered = new List<string>();

        var result = await Ask(member, network).AskAsync(Question(provider, "standard"), CancellationToken.None,
            (delta, _) =>
            {
                delivered.Add(delta);
                return Task.CompletedTask;
            });

        Assert.Equal(1, network.Calls);
        Assert.Equal(new Uri(protocol == "OpenAI" ? "https://gateway.test/v1/chat/completions"
            : $"{new AssistantOptions().BaseUrl}/v1/messages"), network.Destination);
        Assert.Equal("standard", network.Model);
        Assert.Null(member.Connection.Settings);
        Assert.Equal(1, await ChargedAsync(admin));
        if (change == "none")
        {
            Assert.True(result.IsSuccess, result.Error?.ToString());
            Assert.Equal("Open Settings.", result.Value.Answer);
            Assert.Equal(provider, result.Value.Provider);
            Assert.Equal("Open Settings.", string.Concat(delivered));
        }
        else
        {
            Assert.Equal(ErrorMessages.Assistant.NotAvailable, result.Error);
            Assert.Empty(delivered);
        }
    }

    [PostgresTheory]
    [InlineData("Anthropic", "none")]
    [InlineData("OpenAI", "none")]
    [InlineData("Anthropic", "rotate")]
    [InlineData("OpenAI", "rotate")]
    [InlineData("Anthropic", "remove")]
    [InlineData("OpenAI", "remove")]
    public async Task Ask_RealAdapter_PersonalKey_PaysOnlyWithThatRevision_AndStopsWhenItChanges(string protocol, string change)
    {
        var revision = Guid.NewGuid();
        var url = protocol == "OpenAI" ? "https://personal.test" : new AssistantOptions().BaseUrl;
        await using var database = await SeedAsync([AppPermissions.Assistant.PersonalKeys], revision, url, protocol);
        await using var admin = Admin(database);
        await using var db = Runtime(database);
        // No shared credential at all: only the member's own key can pay.
        var options = new AssistantOptions
        {
            Enabled = true,
            AllowPersonalKeys = true,
            Model = "standard",
            Protocol = protocol,
            BaseUrl = url
        };
        var member = await MemberAsync(db, options);
        var network = new SyntheticProvider(SyntheticAnswer(protocol, "Open ", "Settings."), async request =>
        {
            Assert.True(request.Headers.Authorization?.Parameter == "private-key"
                || (request.Headers.TryGetValues("x-api-key", out var sent) && sent.Single() == "private-key"));
            Assert.Null(member.Connection.Settings);
            var keys = admin.Set<AssistantPersonalKey>().Where(k => k.UserId == _user);
            if (change == "rotate")
            {
                await keys.ExecuteUpdateAsync(k => k.SetProperty(x => x.Revision, Guid.NewGuid()));
            }
            else if (change == "remove")
            {
                await keys.ExecuteDeleteAsync();
            }
            _clock.Advance(AssistantService.SwitchRecheckInterval * 2);
        });
        var delivered = new List<string>();

        var result = await Ask(member, network).AskAsync(
            Question("Default", "standard") with { PersonalKeyRevision = revision }, CancellationToken.None,
            (delta, _) =>
            {
                delivered.Add(delta);
                return Task.CompletedTask;
            });

        Assert.Equal(1, network.Calls);
        Assert.Equal(new Uri(url + (protocol == "OpenAI" ? "/v1/chat/completions" : "/v1/messages")), network.Destination);
        Assert.Equal("standard", network.Model);
        Assert.Null(member.Connection.Settings);
        // Personal billing still counts toward the deployment and workspace request limits.
        Assert.Equal(1, await ChargedAsync(admin));
        Assert.Equal(1, await admin.Set<AssistantWorkspaceUsage>()
            .Where(x => x.TenantId == _tenant && x.AccountId == _user).Select(x => x.Requests).SingleAsync());
        if (change == "none")
        {
            Assert.True(result.IsSuccess, result.Error?.ToString());
            Assert.Equal("Open Settings.", result.Value.Answer);
            Assert.Equal("Open Settings.", string.Concat(delivered));
        }
        else
        {
            Assert.Equal(ErrorMessages.Assistant.NotAvailable, result.Error);
            Assert.Empty(delivered);
        }
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ask_RealAdapter_SavedConversation_AppendsOnlyWhileHistoryIsStillGranted(bool loseHistory)
    {
        await using var database = await SeedAsync([AppPermissions.Assistant.History]);
        await using var admin = Admin(database);
        await using var db = Runtime(database);
        var options = MultiProvider();
        var member = await MemberAsync(db, options, history: true);
        var created = await member.History.CreateAsync(default);
        Assert.True(created.IsSuccess, created.Error?.ToString());
        var id = created.Value.Summary.Id;
        var network = new SyntheticProvider(SyntheticAnswer("Anthropic", "Open ", "Settings."), async _ =>
        {
            if (loseHistory)
            {
                await admin.Set<WorkspaceRolePermission>()
                    .Where(p => p.Permission == AppPermissions.Assistant.History).ExecuteDeleteAsync();
            }
            _clock.Advance(AssistantService.SwitchRecheckInterval * 2);
        });

        var result = await Ask(member, network).AskAsync(
            Question("Default", "standard") with { ConversationId = id }, CancellationToken.None);

        Assert.Equal(1, network.Calls);
        Assert.Equal(new Uri($"{new AssistantOptions().BaseUrl}/v1/messages"), network.Destination);
        Assert.Equal("standard", network.Model);
        Assert.Equal(1, await ChargedAsync(admin));
        var row = await admin.Set<WorkspaceConversation>().AsNoTracking().SingleAsync();
        if (loseHistory)
        {
            Assert.Equal(ErrorMessages.Assistant.NotAvailable, result.Error);
            Assert.Equal(0, row.TurnCount);
            Assert.False(await admin.Set<WorkspaceExchange>().AnyAsync());
        }
        else
        {
            Assert.True(result.IsSuccess, result.Error?.ToString());
            Assert.Equal(1, row.TurnCount);
            var saved = await member.History.GetAsync(id, default);
            Assert.Equal(("Help", "Open Settings."), (Assert.Single(saved.Value.Turns).Question, saved.Value.Turns[0].Answer));
        }
    }

    private async Task<PostgresRestrictedRoleDatabase> SeedAsync(string[]? grants = null, Guid? personalKey = null,
        string personalDestination = "https://api.anthropic.com", string personalProtocol = "Anthropic")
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
                new AssistantSetting
                {
                    Id = AssistantSetting.SingletonId,
                    IsEnabled = true,
                    Revision = Guid.NewGuid(),
                    ConnectionRevision = Guid.NewGuid(),
                    UpdatedAt = now
                },
                new WorkspaceInstallation { DefaultWorkspaceId = _tenant, Multiple = true },
                new Workspace { Id = _tenant, Name = "Team", Status = WorkspaceStatus.Active },
                new WorkspaceMembership { TenantId = _tenant, Id = Guid.NewGuid(), UserId = owner, IsOwner = true },
                new WorkspaceMembership { TenantId = _tenant, Id = _member, UserId = _user },
                new WorkspaceRole { TenantId = _tenant, Id = _role, Rank = 5, Name = "Staff", NormalizedName = "STAFF" },
                new WorkspaceRoleAssignment { TenantId = _tenant, RoleId = _role, MembershipId = _member });
            foreach (var permission in (grants ?? []).Prepend(AppPermissions.Assistant.Use))
            {
                db.Add(new WorkspaceRolePermission { TenantId = _tenant, RoleId = _role, Permission = permission });
            }
            if (personalKey is Guid revision)
            {
                db.Add(new AssistantPersonalKey
                {
                    UserId = _user,
                    Provider = "Default",
                    Revision = revision,
                    EncryptedKey = _encryption.Encrypt(JsonSerializer.Serialize(new
                    {
                        Owner = _user,
                        Revision = revision,
                        Provider = "Default",
                        Destination = personalDestination,
                        Protocol = personalProtocol,
                        Key = "private-key"
                    }))
                });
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
