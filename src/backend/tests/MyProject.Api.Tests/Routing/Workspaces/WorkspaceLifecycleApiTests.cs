using System.Net;
using Microsoft.EntityFrameworkCore;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Features.Audit;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Api.Tests.Routing.Workspaces;

/// <summary>Operator suspension and resumption through signed requests to the restricted database.</summary>
public sealed class WorkspaceLifecycleApiTests(WorkspaceAdmissionFactory factory) : IClassFixture<WorkspaceAdmissionFactory>
{
    private const string Path = "/api/v1/admin/workspaces";

    [PostgresFact]
    public async Task SuspendAndResume_RequireLiveOperatorAndAffectOnlyTheChosenWorkspace()
    {
        var actor = await factory.CreateOperatorAsync();
        var fresh = await factory.SignInAsync(actor, TimeSpan.FromMinutes(1));
        var stale = await factory.SignInAsync(actor, TimeSpan.FromMinutes(16));
        var a = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var b = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var memberA = await factory.CreateAccountAsync();
        var memberB = await factory.CreateAccountAsync();
        await factory.JoinAsync(a.TenantId, memberA.UserId, a.RoleId);
        await factory.JoinAsync(b.TenantId, memberB.UserId, b.RoleId);
        using var anonymous = factory.CreateClient();
        using var clientA = Client(memberA.Token);
        using var clientB = Client(memberB.Token);
        using var admin = Client(fresh.Token);
        using var staleAdmin = Client(stale.Token);
        var suspendA = $"{Path}/{a.TenantId}/suspend";
        var resumeA = $"{Path}/{a.TenantId}/resume";
        await using var verify = factory.CreateAdminContext();
        var memberships = await MembershipsAsync(verify);

        // Missing installation: no lifecycle decisions at all.
        await verify.Set<WorkspaceInstallation>().ExecuteDeleteAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync(suspendA, null)).StatusCode);
        verify.Add(new WorkspaceInstallation { DefaultWorkspaceId = b.TenantId, Multiple = false });
        await verify.SaveChangesAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync(suspendA, null)).StatusCode);
        await ProblemDetailsAssert.HasCodeAsync(await clientA.PostAsync(suspendA, null), 403, "auth_insufficient_permissions");
        await ProblemDetailsAssert.HasCodeAsync(await staleAdmin.PostAsync(suspendA, null), 403, "workspace_sign_in_required");
        // One workspace mode serves only the default workspace.
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync(suspendA, null)).StatusCode);
        await verify.Set<WorkspaceInstallation>().ExecuteUpdateAsync(s => s.SetProperty(x => x.Multiple, true));
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync(suspendA + "?tenantId=" + b.TenantId, null)).StatusCode);
        using (var competing = new StringContent($$"""{"tenantId":"{{b.TenantId}}"}"""))
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync(suspendA, competing)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync($"{Path}/{Guid.NewGuid()}/suspend", null)).StatusCode);
        Assert.False(await LifecycleEvents(verify).AnyAsync());
        Assert.Equal(HttpStatusCode.OK, (await clientA.GetAsync(Authority(a.TenantId))).StatusCode);

        using (var suspended = await admin.PostAsync(suspendA, null))
        {
            Assert.Equal(HttpStatusCode.NoContent, suspended.StatusCode);
            Assert.Empty(await suspended.Content.ReadAsStringAsync());
        }

        Assert.Equal(HttpStatusCode.NotFound, (await clientA.GetAsync(Authority(a.TenantId))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await clientB.GetAsync(Authority(b.TenantId))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(Authority(a.TenantId))).StatusCode);
        await ProblemDetailsAssert.HasCodeAsync(await admin.PostAsync(suspendA, null), 409, "workspace_offer_changed");
        await ProblemDetailsAssert.HasCodeAsync(await admin.PostAsync($"{Path}/{b.TenantId}/resume", null), 409,
            "workspace_offer_changed");
        var listing = await admin.GetAsync(Path);
        var text = await listing.Content.ReadAsStringAsync();
        Assert.Contains("Suspended", text, StringComparison.Ordinal);
        Assert.DoesNotContain(memberA.UserId.ToString(), text, StringComparison.OrdinalIgnoreCase);

        using (var competing = new StringContent($$"""{"tenantId":"{{b.TenantId}}"}"""))
        {
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync(resumeA, competing)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync(resumeA, null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await clientA.GetAsync(Authority(a.TenantId))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(Authority(a.TenantId))).StatusCode);
        await ProblemDetailsAssert.HasCodeAsync(await admin.PostAsync(resumeA, null), 409, "workspace_offer_changed");

        verify.ChangeTracker.Clear();
        Assert.Equal(memberships, await MembershipsAsync(verify));
        Assert.Empty(await verify.Set<WorkspaceOwnerOffer>().ToListAsync());
        var events = await LifecycleEvents(verify).OrderBy(e => e.CreatedAt).ToListAsync();
        Assert.Equal([AuditActions.AdminSuspendWorkspace, AuditActions.AdminResumeWorkspace], events.Select(e => e.Action));
        Assert.All(events, e =>
        {
            Assert.Equal(actor, e.UserId);
            Assert.Null(e.TargetEntityId);
            Assert.Contains(a.TenantId.ToString(), e.Metadata, StringComparison.Ordinal);
        });

        // A revoked operator's token still carries the wildcard, but the live recheck refuses it.
        var revoked = await factory.CreateOperatorAsync();
        using var revokedAdmin = Client((await factory.SignInAsync(revoked, TimeSpan.FromMinutes(1))).Token);
        await verify.UserRoles.Where(r => r.UserId == revoked).ExecuteDeleteAsync();
        await ProblemDetailsAssert.HasCodeAsync(await revokedAdmin.PostAsync(suspendA, null), 403,
            "auth_insufficient_permissions");
        Assert.Equal(WorkspaceStatus.Active,
            (await verify.Set<Workspace>().AsNoTracking().SingleAsync(w => w.Id == a.TenantId)).Status);
        Assert.Equal(2, await LifecycleEvents(verify).CountAsync());
        await ProblemDetailsAssert.HasCodeAsync(await clientA.PostAsync(resumeA, null), 403, "auth_insufficient_permissions");

        // The audit event is mandatory: if it cannot be stored, the suspension is rolled back with it.
        await verify.Database.ExecuteSqlRawAsync("""
            CREATE FUNCTION audit.refuse_lifecycle() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                RAISE EXCEPTION 'audit unavailable';
            END $$;
            CREATE TRIGGER refuse_lifecycle BEFORE INSERT ON audit."AuditEvents" FOR EACH ROW
                WHEN (NEW."Action" = 'AdminSuspendWorkspace') EXECUTE FUNCTION audit.refuse_lifecycle();
            """);
        try
        {
            using var failed = await admin.PostAsync(suspendA, null);
            Assert.Equal(HttpStatusCode.InternalServerError, failed.StatusCode);
            var body = await failed.Content.ReadAsStringAsync();
            Assert.Contains("\"code\"", body, StringComparison.Ordinal);
            Assert.DoesNotContain("audit unavailable", body, StringComparison.Ordinal);
            Assert.DoesNotContain("AuditEvents", body, StringComparison.Ordinal);
        }
        finally
        {
            await verify.Database.ExecuteSqlRawAsync("""
                DROP TRIGGER refuse_lifecycle ON audit."AuditEvents";
                DROP FUNCTION audit.refuse_lifecycle();
                """);
        }

        Assert.Equal(WorkspaceStatus.Active,
            (await verify.Set<Workspace>().AsNoTracking().SingleAsync(w => w.Id == a.TenantId)).Status);
        Assert.Equal(HttpStatusCode.OK, (await clientA.GetAsync(Authority(a.TenantId))).StatusCode);
        Assert.Equal(2, await LifecycleEvents(verify).CountAsync());
    }

    private HttpClient Client(string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }

    private static string Authority(Guid id) => $"/api/v1/t/{id:D}/authority";

    private static IQueryable<AuditEvent> LifecycleEvents(MyProjectDbContext db) =>
        db.AuditEvents.AsNoTracking().Where(e => e.Action == AuditActions.AdminSuspendWorkspace
            || e.Action == AuditActions.AdminResumeWorkspace);

    private static Task<string[]> MembershipsAsync(MyProjectDbContext db) =>
        db.Set<WorkspaceMembership>().AsNoTracking().OrderBy(m => m.Id)
            .Select(m => m.TenantId + ":" + m.Id + ":" + m.UserId + ":" + m.IsOwner + ":" + m.IsSuspended + ":"
                + m.OwnerApprovedAfterLockId)
            .ToArrayAsync();
}
