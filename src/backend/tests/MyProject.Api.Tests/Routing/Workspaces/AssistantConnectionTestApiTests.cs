using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Features.Assistant;
using MyProject.Application.Features.Assistant.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Assistant.Models;
using MyProject.Infrastructure.Features.Assistant.Options;
using MyProject.Infrastructure.Features.Assistant.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Shared;

namespace MyProject.Api.Tests.Routing.Workspaces;

/// <summary>
/// The platform connection test through signed requests to the restricted PostgreSQL database, with the real assistant
/// services and a fake provider. Authority is read live from committed roles, never from the token alone.
/// </summary>
public sealed class AssistantConnectionTestApiTests(WorkspaceAdmissionFactory factory)
    : IClassFixture<WorkspaceAdmissionFactory>
{
    private const string Path = "/api/v1/admin/assistant/test";
    private const string Question = "How do I open Settings?";

    [PostgresFact]
    public async Task TestConnection_LiveManager_SendsOnlyTheFixedMessageAndReservesOnlyGlobalCounters()
    {
        await ResetAsync(userLimit: 5, deploymentLimit: 10);
        var (provider, host) = Host();
        await using var _ = host;
        var manager = await CreateManagerAsync();
        var superuser = await factory.CreateAccountAsync(operatorRole: true);
        var workspace = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Assistant.Use);
        await factory.JoinAsync(workspace.TenantId, manager.UserId, workspace.RoleId);
        using var client = Client(host, manager.Token);

        // Every caller-supplied selector is ignored: the body, the query and a workspace header.
        using var request = new HttpRequestMessage(HttpMethod.Post,
            $"{Path}?tenantId={workspace.TenantId}&provider=Other&model=premium&question=Leak")
        {
            Content = JsonContent.Create(new
            {
                question = "Leak",
                locale = "cs",
                provider = "Other",
                model = "premium",
                personalKeyRevision = Guid.NewGuid(),
                conversationId = Guid.NewGuid(),
                expectedMembershipId = Guid.NewGuid()
            })
        };
        request.Headers.Add("X-Workspace-Id", workspace.TenantId.ToString());
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Empty(await response.Content.ReadAsStringAsync());

        var prompt = Assert.IsType<AssistantPrompt>(Assert.Single(provider.ReceivedCalls()).GetArguments()[0]);
        Assert.Contains(Question, prompt.UserMessage, StringComparison.Ordinal);
        Assert.DoesNotContain("Leak", prompt.UserMessage, StringComparison.Ordinal);
        Assert.Empty(prompt.History);

        await using var verify = factory.CreateAdminContext();
        Assert.Equal(new Dictionary<Guid, int> { [Guid.Empty] = 1, [manager.UserId] = 1 }, await CountersAsync(verify));
        Assert.False(await verify.Set<AssistantWorkspaceUsage>().AnyAsync());
        Assert.False(await verify.Set<WorkspaceConversation>().AnyAsync());
        var milestone = Assert.Single(await UsageEventsAsync(verify));
        Assert.Null(milestone.UserId);
        Assert.Contains("\"requests\": 1", milestone.Metadata, StringComparison.Ordinal);
        Assert.Contains("\"authorityScope\": \"platform\"", milestone.Metadata, StringComparison.Ordinal);

        // An operator gets the platform permission by name.
        using var operatorClient = Client(host, superuser.Token);
        Assert.Equal(HttpStatusCode.NoContent, (await operatorClient.PostAsync(Path, null)).StatusCode);
        Assert.Equal(2, provider.ReceivedCalls().Count());
        Assert.Equal(new Dictionary<Guid, int> { [Guid.Empty] = 2, [manager.UserId] = 1, [superuser.UserId] = 1 }, await CountersAsync(verify));
    }

    [PostgresFact]
    public async Task MemberRequests_AcrossWorkspaces_RecordOnlyAggregateDeploymentMilestones()
    {
        await ResetAsync(userLimit: 4, deploymentLimit: 4);
        var (provider, host) = Host();
        await using var _ = host;
        var account = await factory.CreateAccountAsync();
        using var client = Client(host, account.Token);
        for (var index = 0; index < 2; index++)
        {
            var workspace = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Assistant.Use);
            var member = await factory.JoinAsync(workspace.TenantId, account.UserId, workspace.RoleId);
            var path = $"/api/v1/t/{workspace.TenantId}/assistant/help";
            var request = new { question = Question, locale = "en", provider = "Default", model = "basic", expectedMembershipId = member };
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(path, request)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync(path, request)).StatusCode);
            // First the per-workspace ceiling, then the deployment budget. Neither refusal writes a receipt.
            await ProblemDetailsAssert.HasCodeAsync(await client.PostAsJsonAsync(path, request), 400, "assistant_quota_exceeded");
        }

        Assert.Equal(4, provider.ReceivedCalls().Count());
        await using var verify = factory.CreateAdminContext();
        var events = await UsageEventsAsync(verify);
        var counts = new List<int>();
        foreach (var (actor, metadata) in events)
        {
            Assert.Null(actor);
            using var json = JsonDocument.Parse(metadata);
            var root = json.RootElement;
            Assert.Equal(["authorityScope", "day", "requests"], root.EnumerateObject().Select(p => p.Name).Order());
            Assert.Equal("platform", root.GetProperty("authorityScope").GetString());
            counts.Add(root.GetProperty("requests").GetInt32());
        }
        Assert.Equal([1, 2, 4], counts.Order());
    }

    [PostgresFact]
    public async Task TestConnection_WithoutLiveAuthorityOrSession_RefusesBeforeAnyReservation()
    {
        await ResetAsync(userLimit: 5, deploymentLimit: 10);
        var (provider, host) = Host();
        await using var _ = host;
        using var anonymous = host.CreateClient();
        await ProblemDetailsAssert.HasCodeAsync(await anonymous.PostAsync(Path, null), 401, "auth_not_authenticated");

        // A platform permission on a tenant-scope role grants nothing, and a member grant is not a platform grant.
        var tenantRole = await factory.CreateAccountWithGrantsAsync(AppPermissions.AssistantSettings.Manage);
        var member = await factory.CreateAccountWithGrantsAsync(AppPermissions.Assistant.Use);
        foreach (var token in new[] { tenantRole.Token, member.Token })
        {
            using var client = Client(host, token);
            await ProblemDetailsAssert.HasCodeAsync(await client.PostAsync(Path, null), 403, "auth_insufficient_permissions");
        }

        // The token and stamp are unchanged, but the role no longer grants the permission.
        var revoked = await CreateManagerAsync();
        using (var stale = Client(host, revoked.Token))
        {
            await factory.WriteAsync(db => db.RemoveRange(db.RoleClaims.Where(c => c.RoleId == revoked.RoleId)));
            await ProblemDetailsAssert.HasCodeAsync(await stale.PostAsync(Path, null), 403, "auth_insufficient_permissions");
        }

        // The role assignment itself is gone.
        var unassigned = await CreateManagerAsync();
        using (var stale = Client(host, unassigned.Token))
        {
            await factory.WriteAsync(db => db.RemoveRange(db.UserRoles.Where(r => r.UserId == unassigned.UserId)));
            await ProblemDetailsAssert.HasCodeAsync(await stale.PostAsync(Path, null), 403, "auth_insufficient_permissions");
        }

        // A revoked session never reserves, whichever layer notices it first.
        var signedOut = await CreateManagerAsync();
        using (var stale = Client(host, signedOut.Token))
        {
            await factory.WriteAsync(db => db.Set<UserSession>().Where(s => s.Id == signedOut.SessionId)
                .ExecuteUpdate(s => s.SetProperty(x => x.RevokedAt, TimeProvider.System.GetUtcNow().UtcDateTime)));
            Assert.Equal(HttpStatusCode.Unauthorized, (await stale.PostAsync(Path, null)).StatusCode);
        }

        Assert.Empty(provider.ReceivedCalls());
        await using var verify = factory.CreateAdminContext();
        Assert.Empty(await CountersAsync(verify));
        Assert.Empty(await UsageEventsAsync(verify));
    }

    [PostgresFact]
    public async Task TestConnection_ClaimRevokedDuringAuthorization_NeverChargesOrDispatches()
    {
        await ResetAsync(userLimit: 5, deploymentLimit: 10);
        var manager = await CreateManagerAsync();
        var (provider, host) = Host();
        await using var lifetime = host;
        using var client = Client(host, manager.Token);
        await using var admin = factory.CreateAdminContext();
        await using var revocation = await admin.Database.BeginTransactionAsync();
        Assert.Equal(1, await admin.RoleClaims.Where(c => c.RoleId == manager.RoleId).ExecuteDeleteAsync());

        // The signed request sees the old committed grant at admission. Wait for the reservation to
        // contend on this transaction before committing, without relying on a delay to order the race.
        var request = client.PostAsync(Path, null);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!await admin.Database.SqlQuery<bool>($"""
            SELECT EXISTS (SELECT 1 FROM pg_catalog.pg_locks
                           WHERE NOT granted AND pg_backend_pid() = ANY(pg_blocking_pids(pid))) AS "Value"
            """).SingleAsync(timeout.Token))
        {
            Assert.False(request.IsCompleted, "The reservation did not wait for the pending role change.");
            await Task.Delay(10, timeout.Token);
        }
        await revocation.CommitAsync();

        await ProblemDetailsAssert.HasCodeAsync(await request, 403, "auth_insufficient_permissions");
        Assert.Empty(provider.ReceivedCalls());
        Assert.Empty(await CountersAsync(admin));
        Assert.Empty(await UsageEventsAsync(admin));
    }

    [PostgresFact]
    public async Task TestConnection_SwitchOffKillSwitchOrMissingCredential_ReturnsNotAvailableWithoutReserving()
    {
        await ResetAsync(userLimit: 5, deploymentLimit: 10, enabled: false);
        var manager = await CreateManagerAsync();
        var (provider, host) = Host();
        await using (host)
        {
            using var client = Client(host, manager.Token);
            await ProblemDetailsAssert.HasCodeAsync(await client.PostAsync(Path, null), 404, "assistant_not_available");

            // A revoked shared credential has no fallback to the environment key.
            await ResetAsync(userLimit: 5, deploymentLimit: 10, destination: string.Empty);
            await ProblemDetailsAssert.HasCodeAsync(await client.PostAsync(Path, null), 404, "assistant_not_available");
        }

        await ResetAsync(userLimit: 5, deploymentLimit: 10);
        var (killed, disabled) = Host(environmentEnabled: false);
        await using (disabled)
        {
            using var client = Client(disabled, manager.Token);
            await ProblemDetailsAssert.HasCodeAsync(await client.PostAsync(Path, null), 404, "assistant_not_available");
        }

        Assert.Empty(provider.ReceivedCalls());
        Assert.Empty(killed.ReceivedCalls());
        await using var verify = factory.CreateAdminContext();
        Assert.Empty(await CountersAsync(verify));
    }

    [PostgresFact]
    public async Task TestConnection_EnforcesAccountAndDeploymentLimitsAndCountsFailedProviderCalls()
    {
        await ResetAsync(userLimit: 2, deploymentLimit: 4);
        var (provider, host) = Host();
        await using var _ = host;
        var first = await CreateManagerAsync();
        var second = await CreateManagerAsync();
        using var a = Client(host, first.Token);
        using var b = Client(host, second.Token);

        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsync(Path, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await a.PostAsync(Path, null)).StatusCode);
        await ProblemDetailsAssert.HasCodeAsync(await a.PostAsync(Path, null), 400, "assistant_quota_exceeded");

        // A billed failure still consumes quota and is never retried on another connection.
        provider.CompleteAsync(Arg.Any<AssistantPrompt>(), Arg.Any<CancellationToken>(),
                Arg.Any<Func<string, CancellationToken, Task>?>())
            .Returns(Result<AssistantCompletion>.Failure(ErrorMessages.Assistant.ProviderFailed, ErrorType.DependencyFailed));
        await ProblemDetailsAssert.HasCodeAsync(await b.PostAsync(Path, null), 424, "assistant_provider_failed");
        provider.CompleteAsync(Arg.Any<AssistantPrompt>(), Arg.Any<CancellationToken>(),
                Arg.Any<Func<string, CancellationToken, Task>?>())
            .Returns(Result<AssistantCompletion>.Success(new(" ", "basic") { Provider = "Default" }));
        await ProblemDetailsAssert.HasCodeAsync(await b.PostAsync(Path, null), 424, "assistant_no_answer");

        await using var verify = factory.CreateAdminContext();
        Assert.Equal(new Dictionary<Guid, int> { [Guid.Empty] = 4, [first.UserId] = 2, [second.UserId] = 2 }, await CountersAsync(verify));
        var third = await CreateManagerAsync();
        using var c = Client(host, third.Token);
        await ProblemDetailsAssert.HasCodeAsync(await c.PostAsync(Path, null), 400, "assistant_quota_exceeded");
        Assert.Equal(4, provider.ReceivedCalls().Count());
        Assert.Equal(new Dictionary<Guid, int> { [Guid.Empty] = 4, [first.UserId] = 2, [second.UserId] = 2 }, await CountersAsync(verify));
        // First use, half and exhaustion of the deployment budget, each committed with its counters.
        Assert.Equal(3, (await UsageEventsAsync(verify)).Count);

        // A counter already on a later day than this server's clock is never moved backwards.
        await factory.WriteAsync(db => db.Set<AssistantUsage>().Where(u => u.Id == Guid.Empty)
            .ExecuteUpdate(u => u.SetProperty(x => x.Day, x => x.Day.AddDays(1))));
        await ProblemDetailsAssert.HasCodeAsync(await c.PostAsync(Path, null), 409, "assistant_reservation_conflict");
        Assert.Equal(4, provider.ReceivedCalls().Count());
    }

    [PostgresFact]
    public async Task TestConnection_ConcurrentRequests_ReserveExactlyTheDeploymentLimit()
    {
        await ResetAsync(userLimit: 50, deploymentLimit: 3);
        var (provider, host) = Host();
        await using var _ = host;
        var managers = new List<HttpClient>();
        for (var i = 0; i < 6; i++)
        {
            managers.Add(Client(host, (await CreateManagerAsync()).Token));
        }

        var responses = await Task.WhenAll(managers.Select(client => client.PostAsync(Path, null)));
        Assert.Equal(3, responses.Count(r => r.StatusCode == HttpStatusCode.NoContent));
        Assert.Equal(3, responses.Count(r => r.StatusCode == HttpStatusCode.BadRequest));
        Assert.Equal(3, provider.ReceivedCalls().Count());
        await using var verify = factory.CreateAdminContext();
        var counters = await CountersAsync(verify);
        Assert.Equal(3, counters[Guid.Empty]);
        Assert.Equal(3, counters.Count(c => c.Key != Guid.Empty && c.Value == 1));
        foreach (var response in responses)
        {
            response.Dispose();
        }
        managers.ForEach(client => client.Dispose());
    }

    private (IAssistantProvider Provider, WebApplicationFactory<Program> Host) Host(bool environmentEnabled = true)
    {
        var provider = Substitute.For<IAssistantProvider>();
        provider.CompleteAsync(Arg.Any<AssistantPrompt>(), Arg.Any<CancellationToken>(),
                Arg.Any<Func<string, CancellationToken, Task>?>())
            .Returns(Result<AssistantCompletion>.Success(new("Answer", "basic") { Provider = "Default" }));
        var host = factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IAssistantService>();
            services.RemoveAll<IAssistantSettingsService>();
            services.RemoveAll<IAssistantProvider>();
            services.AddScoped<IAssistantService, AssistantService>();
            services.AddScoped<IAssistantSettingsService, AssistantSettingsService>();
            services.AddSingleton(provider);
            services.AddSingleton<IOptions<AssistantOptions>>(Options.Create(new AssistantOptions
            {
                Enabled = environmentEnabled,
                ApiKey = "test-only",
                Model = "basic",
                EncryptionKey = new string('x', 64)
            }));
        }));
        return (provider, host);
    }

    private static HttpClient Client(WebApplicationFactory<Program> host, string token)
    {
        var client = host.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }

    /// <summary>A platform-scope role holding only the assistant settings permission, with a live session.</summary>
    private async Task<(Guid UserId, Guid SessionId, string Token, Guid RoleId)> CreateManagerAsync()
    {
        var (userId, _, _) = await factory.CreateAccountAsync();
        var roleId = Guid.NewGuid();
        var name = $"Assistant-{roleId:N}";
        await factory.WriteAsync(db =>
        {
            db.Add(new ApplicationRole { Id = roleId, Name = name, NormalizedName = name.ToUpperInvariant(), Scope = RoleScope.Platform });
            db.Add(new IdentityRoleClaim<Guid>
            {
                RoleId = roleId,
                ClaimType = AppPermissions.ClaimType,
                ClaimValue = AppPermissions.AssistantSettings.Manage
            });
            db.Add(new IdentityUserRole<Guid> { UserId = userId, RoleId = roleId });
        });
        var (sessionId, token) = await factory.SignInAsync(userId, proofAge: null);
        return (userId, sessionId, token, roleId);
    }

    /// <summary>Replace the switch and clear every counter and usage event, as the class shares one database.</summary>
    private Task ResetAsync(int userLimit, int deploymentLimit, bool enabled = true, string? destination = null) =>
        factory.WriteAsync(db =>
        {
            db.Set<AssistantUsage>().ExecuteDelete();
            db.Set<AssistantWorkspaceUsage>().ExecuteDelete();
            db.AuditEvents.Where(e => e.Action == AuditActions.AssistantUsage).ExecuteDelete();
            db.Set<AssistantSetting>().ExecuteDelete();
            db.Add(new AssistantSetting
            {
                Id = AssistantSetting.SingletonId,
                IsEnabled = enabled,
                Destination = destination,
                UserLimit = userLimit,
                DeploymentLimit = deploymentLimit,
                Revision = Guid.NewGuid(),
                ConnectionRevision = Guid.NewGuid(),
                UpdatedAt = DateTime.UtcNow
            });
        });

    private static Task<Dictionary<Guid, int>> CountersAsync(MyProjectDbContext db) =>
        db.Set<AssistantUsage>().AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.Requests);

    private static async Task<List<(Guid? UserId, string Metadata)>> UsageEventsAsync(MyProjectDbContext db) =>
        (await db.AuditEvents.AsNoTracking().Where(e => e.Action == AuditActions.AssistantUsage)
            .Select(e => new { e.UserId, e.Metadata }).ToListAsync())
        .Select(e => (e.UserId, e.Metadata ?? string.Empty)).ToList();
}
