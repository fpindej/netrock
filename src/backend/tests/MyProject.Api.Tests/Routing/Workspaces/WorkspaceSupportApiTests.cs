using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MyProject.Api.Tests.Contracts;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Features.Audit;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Infrastructure.Tenancy.Support;

namespace MyProject.Api.Tests.Routing.Workspaces;

/// <summary>Operator support grants through signed requests to the restricted database.</summary>
public sealed class WorkspaceSupportApiTests(WorkspaceAdmissionFactory factory) : IClassFixture<WorkspaceAdmissionFactory>
{
    private const string Grants = "/api/v1/admin/workspace-support";
    private const string Exits = "/api/v1/account/workspace-support";

    [PostgresFact]
    public async Task StartWorkspaceSupport_AcceptsOnlyAnExactReasonWithNoOtherInput()
    {
        var actor = await factory.CreateOperatorAsync();
        using var admin = Client((await factory.SignInAsync(actor, TimeSpan.FromMinutes(1))).Token);
        var workspace = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var other = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        await EnsureMultipleAsync(workspace.TenantId);
        var start = Start(workspace.TenantId);
        await using var verify = factory.CreateAdminContext();

        string[] invalid =
        [
            """{"reason":"supportRequest"}""",
            """{"reason":"SUPPORTREQUEST"}""",
            """{"reason":" SupportRequest"}""",
            """{"reason":"0"}""",
            """{"reason":0}""",
            """{"reason":"SupportRequest,OwnerRecovery"}""",
            """{"reason":"Impersonation"}""",
            """{"reason":""}""",
            """{"reason":null}""",
            """{}""",
            "",
            "null",
            """{"Reason":"SupportRequest","reason":"OwnerRecovery","note":"x"}""",
            $$"""{"reason":"SupportRequest","tenantId":"{{other.TenantId}}"}""",
            $$"""{"reason":"SupportRequest","workspaceId":"{{other.TenantId}}"}"""
        ];
        foreach (var body in invalid)
        {
            using var response = await admin.PostAsync(start, Json(body));
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{body} => {response.StatusCode}");
            Assert.Contains("\"code\"", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        using (var noBody = await admin.PostAsync(start, null))
        {
            // No content type at all: the framework refuses the body before the action, as for every JSON command.
            Assert.Equal(HttpStatusCode.UnsupportedMediaType, noBody.StatusCode);
        }
        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.PostAsync($"{start}?tenantId={other.TenantId}", Json(Reason("SupportRequest")))).StatusCode);
        using (var header = new HttpRequestMessage(HttpMethod.Post, start) { Content = Json(Reason("SupportRequest")) })
        {
            header.Headers.Add("X-Workspace-Id", other.TenantId.ToString());
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.SendAsync(header)).StatusCode);
        }

        Assert.False(await verify.Set<WorkspaceSupportGrant>().AnyAsync(g => g.OperatorUserId == actor));
        Assert.False(await SupportEvents(verify).AnyAsync(e => e.UserId == actor));

        foreach (var reason in Enum.GetNames<SupportGrantReason>())
        {
            using var started = await admin.PostAsync(start, Json(Reason(reason)));
            Assert.Equal(HttpStatusCode.Created, started.StatusCode);
            var receipt = (await started.Content.ReadFromJsonAsync<WorkspaceSupportReceiptContract>())!;
            var listed = Assert.Single((await ListAsync(admin))!, g => g.Id == receipt.Id);
            Assert.Equal((reason, true), (listed.Reason, listed.CanInspect));
            using var exited = await admin.PostAsync($"{Exits}/{receipt.Id}/exit", null);
            Assert.Equal(HttpStatusCode.NoContent, exited.StatusCode);
        }
    }

    [PostgresFact]
    public async Task SupportGrants_RequireLiveOperatorAndExposeOnlyTheOwnSessionsAggregates()
    {
        var operatorA = await factory.CreateOperatorAsync();
        var operatorB = await factory.CreateOperatorAsync();
        var a = await factory.SignInAsync(operatorA, TimeSpan.FromMinutes(1));
        var aElsewhere = await factory.SignInAsync(operatorA, TimeSpan.FromMinutes(1));
        var b = await factory.SignInAsync(operatorB, TimeSpan.FromMinutes(1));
        var bStale = await factory.SignInAsync(operatorB, TimeSpan.FromMinutes(16));
        var member = await factory.CreateAccountAsync();
        var target = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var second = await factory.CreateWorkspaceAsync(WorkspaceStatus.Suspended);
        var pending = await factory.CreateWorkspaceAsync(WorkspaceStatus.Pending);
        await factory.JoinAsync(target.TenantId, member.UserId, target.RoleId);
        using var anonymous = factory.CreateClient();
        using var memberClient = Client(member.Token);
        using var adminA = Client(a.Token);
        using var adminAElsewhere = Client(aElsewhere.Token);
        using var adminB = Client(b.Token);
        using var staleB = Client(bStale.Token);
        await using var verify = factory.CreateAdminContext();
        var supportRequest = Reason("SupportRequest");

        // Before the cutover there is no workspace to support.
        await verify.Set<WorkspaceInstallation>().ExecuteDeleteAsync();
        // Peer review of open grants does not depend on the installation mode.
        Assert.Equal(HttpStatusCode.OK, (await adminA.GetAsync(Grants)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminA.PostAsync(Start(target.TenantId), Json(supportRequest))).StatusCode);
        // One workspace mode serves only the default workspace.
        verify.Add(new WorkspaceInstallation { DefaultWorkspaceId = second.TenantId, Multiple = false });
        await verify.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await adminA.PostAsync(Start(target.TenantId), Json(supportRequest))).StatusCode);
        await verify.Set<WorkspaceInstallation>().ExecuteUpdateAsync(s => s.SetProperty(x => x.Multiple, true));

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Grants)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync(Start(target.TenantId), Json(supportRequest))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync($"{Exits}/{Guid.NewGuid()}/exit", null)).StatusCode);
        await ProblemDetailsAssert.HasCodeAsync(await memberClient.GetAsync(Grants), 403, "auth_insufficient_permissions");
        await ProblemDetailsAssert.HasCodeAsync(await memberClient.PostAsync(Start(target.TenantId), Json(supportRequest)), 403,
            "auth_insufficient_permissions");
        await ProblemDetailsAssert.HasCodeAsync(await staleB.PostAsync(Start(target.TenantId), Json(supportRequest)), 403,
            "workspace_sign_in_required");
        Assert.Equal(HttpStatusCode.NotFound, (await adminA.PostAsync(Start(pending.TenantId), Json(supportRequest))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminA.PostAsync(Start(Guid.NewGuid()), Json(supportRequest))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await adminA.PostAsync($"/api/v1/admin/workspaces/{target.TenantId.ToString().ToUpperInvariant()}/support",
                Json(supportRequest))).StatusCode);
        Assert.False(await verify.Set<WorkspaceSupportGrant>().AnyAsync(g => g.OperatorUserId == operatorA || g.OperatorUserId == operatorB));

        using var started = await adminA.PostAsync(Start(target.TenantId), Json(supportRequest));
        Assert.Equal(HttpStatusCode.Created, started.StatusCode);
        Assert.True(started.Headers.CacheControl?.NoStore);
        Assert.Null(started.Headers.Location);
        await AssertPropertiesAsync(started, "id", "tenantId", "expiresAt");
        var grantA = (await started.Content.ReadFromJsonAsync<WorkspaceSupportReceiptContract>())!;
        Assert.Equal(target.TenantId, grantA.TenantId);
        await ProblemDetailsAssert.HasCodeAsync(await adminA.PostAsync(Start(second.TenantId), Json(supportRequest)), 409,
            "workspace_support_conflict");
        await ProblemDetailsAssert.HasCodeAsync(await adminAElsewhere.PostAsync(Start(target.TenantId), Json(supportRequest)), 409,
            "workspace_support_conflict");
        // A suspended workspace stays reachable for diagnosis.
        using var startedB = await adminB.PostAsync(Start(second.TenantId), Json(Reason("LifecycleReview")));
        Assert.Equal(HttpStatusCode.Created, startedB.StatusCode);
        var grantB = (await startedB.Content.ReadFromJsonAsync<WorkspaceSupportReceiptContract>())!;

        // Peers see each other's grants; the holder is told apart by operatorUserId.
        using (var listing = await adminB.GetAsync(Grants))
        {
            Assert.Equal(HttpStatusCode.OK, listing.StatusCode);
            Assert.True(listing.Headers.CacheControl?.NoStore);
            var text = await listing.Content.ReadAsStringAsync();
            Assert.DoesNotContain(member.UserId.ToString(), text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("\"Workspace\"", text, StringComparison.Ordinal);
            using var json = JsonDocument.Parse(text);
            Assert.All(json.RootElement.EnumerateArray(), e => Assert.Equal(
                ["canInspect", "expiresAt", "id", "operatorUserId", "reason", "startedAt", "tenantId"],
                e.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)));
            var grants = JsonSerializer.Deserialize<WorkspaceSupportGrantContract[]>(text, JsonSerializerOptions.Web)!;
            var entryA = Assert.Single(grants, g => g.Id == grantA.Id);
            Assert.Equal(new WorkspaceSupportGrantContract(grantA.Id, operatorA, target.TenantId, "SupportRequest",
                entryA.StartedAt, grantA.ExpiresAt, CanInspect: false), entryA);
            Assert.Equal(WorkspaceSupportGrantLimits.Lifetime, entryA.ExpiresAt - entryA.StartedAt);
            var entryB = Assert.Single(grants, g => g.Id == grantB.Id);
            Assert.Equal((operatorB, true), (entryB.OperatorUserId, entryB.CanInspect));
            // No session identifier is ever disclosed, the caller's own included.
            Assert.DoesNotContain("session", text, StringComparison.OrdinalIgnoreCase);
        }

        // Only the session that started a grant may inspect it: not the holder's other session, not a peer.
        var fromA = (await ListAsync(adminA))!;
        Assert.Equal((true, false), (Assert.Single(fromA, g => g.Id == grantA.Id).CanInspect,
            Assert.Single(fromA, g => g.Id == grantB.Id).CanInspect));
        var fromAElsewhere = (await ListAsync(adminAElsewhere))!;
        Assert.Equal((false, false), (Assert.Single(fromAElsewhere, g => g.Id == grantA.Id).CanInspect,
            Assert.Single(fromAElsewhere, g => g.Id == grantB.Id).CanInspect));
        Assert.Equal(HttpStatusCode.BadRequest, (await adminA.GetAsync($"{Grants}?workspaceId={target.TenantId}")).StatusCode);

        // Diagnostics: counts only, and only from the session that started the grant.
        var diagnostics = $"{Grants}/{grantA.Id}";
        using (var read = await adminA.GetAsync(diagnostics))
        {
            Assert.Equal(HttpStatusCode.OK, read.StatusCode);
            Assert.True(read.Headers.CacheControl?.NoStore);
            var text = await read.Content.ReadAsStringAsync();
            Assert.DoesNotContain(member.UserId.ToString(), text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(target.RoleId.ToString(), text, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(new WorkspaceSupportDiagnosticsContract(grantA.Id, target.TenantId, "Workspace", "Active",
                    grantA.ExpiresAt, 2, 0, 1, 0, 1),
                JsonSerializer.Deserialize<WorkspaceSupportDiagnosticsContract>(text, JsonSerializerOptions.Web));
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await adminA.GetAsync($"{diagnostics}?tenantId={target.TenantId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminAElsewhere.GetAsync(diagnostics)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminB.GetAsync(diagnostics)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminA.GetAsync($"{Grants}/{grantB.Id}")).StatusCode);
        Assert.Equal(new WorkspaceSupportDiagnosticsContract(grantB.Id, second.TenantId, "Workspace", "Suspended",
                grantB.ExpiresAt, 1, 0, 1, 0, 1),
            await adminB.GetFromJsonAsync<WorkspaceSupportDiagnosticsContract>($"{Grants}/{grantB.Id}"));
        Assert.Equal(HttpStatusCode.NotFound, (await adminA.GetAsync($"{Grants}/{Guid.NewGuid()}")).StatusCode);
        await ProblemDetailsAssert.HasCodeAsync(await memberClient.GetAsync(diagnostics), 403, "auth_insufficient_permissions");
        // The grant gives no workspace authority.
        Assert.Equal(HttpStatusCode.NotFound, (await adminA.GetAsync($"/api/v1/t/{target.TenantId:D}/authority")).StatusCode);

        // Revocation is for peers only, with a recent sign-in and no other input.
        await ProblemDetailsAssert.HasCodeAsync(await adminA.PostAsync($"{Grants}/{grantA.Id}/revoke", null), 409,
            "workspace_support_conflict");
        await ProblemDetailsAssert.HasCodeAsync(await staleB.PostAsync($"{Grants}/{grantA.Id}/revoke", null), 403,
            "workspace_sign_in_required");
        await ProblemDetailsAssert.HasCodeAsync(await memberClient.PostAsync($"{Grants}/{grantA.Id}/revoke", null), 403,
            "auth_insufficient_permissions");
        Assert.Equal(HttpStatusCode.BadRequest, (await adminB.PostAsync($"{Grants}/{grantA.Id}/revoke", Json("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await adminB.PostAsync($"{Grants}/{grantA.Id}/revoke?tenantId={target.TenantId}", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminB.PostAsync($"{Grants}/{Guid.NewGuid()}/revoke", null)).StatusCode);
        using (var revoked = await adminB.PostAsync($"{Grants}/{grantA.Id}/revoke", null))
        {
            Assert.Equal(HttpStatusCode.NoContent, revoked.StatusCode);
            Assert.Empty(await revoked.Content.ReadAsStringAsync());
        }
        Assert.Equal(HttpStatusCode.NotFound, (await adminA.GetAsync(diagnostics)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminB.PostAsync($"{Grants}/{grantA.Id}/revoke", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await adminA.PostAsync($"{Exits}/{grantA.Id}/exit", null)).StatusCode);
        Assert.DoesNotContain((await ListAsync(adminA))!, g => g.Id == grantA.Id);

        // A demoted holder is refused everywhere except giving up their own grant.
        using var restarted = await adminA.PostAsync(Start(target.TenantId), Json(Reason("OwnerRecovery")));
        Assert.Equal(HttpStatusCode.Created, restarted.StatusCode);
        var grantA2 = (await restarted.Content.ReadFromJsonAsync<WorkspaceSupportReceiptContract>())!;
        await verify.UserRoles.Where(r => r.UserId == operatorA).ExecuteDeleteAsync();
        await ProblemDetailsAssert.HasCodeAsync(await adminA.GetAsync(Grants), 403, "auth_insufficient_permissions");
        await ProblemDetailsAssert.HasCodeAsync(await adminA.GetAsync($"{Grants}/{grantA2.Id}"), 403, "auth_insufficient_permissions");
        await ProblemDetailsAssert.HasCodeAsync(await adminA.PostAsync($"{Grants}/{grantB.Id}/revoke", null), 403,
            "auth_insufficient_permissions");
        Assert.Equal(HttpStatusCode.NotFound, (await adminA.PostAsync($"{Exits}/{grantB.Id}/exit", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await memberClient.PostAsync($"{Exits}/{grantA2.Id}/exit", null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await adminAElsewhere.PostAsync($"{Exits}/{grantA2.Id}/exit", Json("{}"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await adminAElsewhere.PostAsync($"{Exits}/{grantA2.Id}/exit?workspaceId={target.TenantId}", null)).StatusCode);
        using (var exited = await adminAElsewhere.PostAsync($"{Exits}/{grantA2.Id}/exit", null))
        {
            Assert.Equal(HttpStatusCode.NoContent, exited.StatusCode);
            Assert.True(exited.Headers.CacheControl?.NoStore);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await adminA.PostAsync($"{Exits}/{grantA2.Id}/exit", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await adminB.PostAsync($"{Exits}/{grantB.Id}/exit", null)).StatusCode);
        Assert.DoesNotContain((await ListAsync(adminB))!, g => g.OperatorUserId == operatorA || g.OperatorUserId == operatorB);

        var events = await SupportEvents(verify)
            .Where(e => e.UserId == operatorA || e.UserId == operatorB).OrderBy(e => e.CreatedAt).ToListAsync();
        Assert.Equal(
        [
            AuditActions.AdminStartWorkspaceSupport, AuditActions.AdminStartWorkspaceSupport,
            AuditActions.AdminRevokeWorkspaceSupport, AuditActions.AdminStartWorkspaceSupport,
            AuditActions.AdminExitWorkspaceSupport, AuditActions.AdminExitWorkspaceSupport
        ], events.Select(e => e.Action));
        Assert.All(events, e => Assert.DoesNotContain(member.UserId.ToString(), e.Metadata ?? "", StringComparison.OrdinalIgnoreCase));
    }

    private async Task EnsureMultipleAsync(Guid defaultWorkspace)
    {
        await using var verify = factory.CreateAdminContext();
        if (!await verify.Set<WorkspaceInstallation>().AnyAsync())
        {
            verify.Add(new WorkspaceInstallation { DefaultWorkspaceId = defaultWorkspace, Multiple = true });
            await verify.SaveChangesAsync();
            return;
        }

        await verify.Set<WorkspaceInstallation>().ExecuteUpdateAsync(s => s.SetProperty(x => x.Multiple, true));
    }

    private static async Task<WorkspaceSupportGrantContract[]?> ListAsync(HttpClient client) =>
        await client.GetFromJsonAsync<WorkspaceSupportGrantContract[]>(Grants);

    private static async Task AssertPropertiesAsync(HttpResponseMessage response, params string[] names)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(names.Order(StringComparer.Ordinal),
            json.RootElement.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
    }

    private HttpClient Client(string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }

    private static string Start(Guid tenantId) => $"/api/v1/admin/workspaces/{tenantId:D}/support";

    private static string Reason(string reason) => $$"""{"reason":"{{reason}}"}""";

    private static StringContent Json(string body) => new(body, Encoding.UTF8, "application/json");

    private static IQueryable<AuditEvent> SupportEvents(MyProjectDbContext db) =>
        db.AuditEvents.AsNoTracking().Where(e => e.Action == AuditActions.AdminStartWorkspaceSupport
            || e.Action == AuditActions.AdminExitWorkspaceSupport
            || e.Action == AuditActions.AdminRevokeWorkspaceSupport
            || e.Action == AuditActions.ExpireWorkspaceSupport);
}
