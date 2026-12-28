using System.Net.Http.Json;
using System.Net;
using System.Text.Json.Serialization;
using System.Text.Json;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Cookies.Constants;
using MyProject.Application.Features.Audit;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Api.Tests.Routing.Workspaces;

/// <summary>
/// Workspace admission through the actual pipeline: signed tokens, session validation, the request
/// scope middleware, authorization and the problem details writer. Every test seeds its own
/// workspaces, all with a role named Support, so state never leaks between tests.
/// </summary>
public sealed class WorkspaceAdmissionTests : IClassFixture<WorkspaceAdmissionFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly WorkspaceAdmissionFactory _factory;

    public WorkspaceAdmissionTests(WorkspaceAdmissionFactory factory)
    {
        _factory = factory;
        _factory.ResetMocks();
    }

    [PostgresFact]
    public async Task Rename_RequiresTheOriginalOwnerMembership_EvenForOperators()
    {
        var account = await _factory.CreateAccountAsync(operatorRole: true);
        var a = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var b = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var unrelated = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var owner = await _factory.JoinAsync(a.TenantId, account.UserId);
        var ordinary = await _factory.JoinAsync(b.TenantId, account.UserId);
        await _factory.WriteAsync(db => db.Set<WorkspaceMembership>().Single(m => m.Id == owner).IsOwner = true);

        using var client = Client(account.Token);
        const string name = "Příliš žluťoučký kůň";
        var path = $"/api/v1/t/{a.TenantId}/name";
        using var stale = await client.PutAsJsonAsync(path, new { expectedMembershipId = ordinary, name });
        await ProblemDetailsAssert.HasCodeAsync(stale, 403, "auth_insufficient_permissions");
        using var nonOwner = await client.PutAsJsonAsync($"/api/v1/t/{b.TenantId}/name", new { expectedMembershipId = ordinary, name });
        await ProblemDetailsAssert.HasCodeAsync(nonOwner, 403, "auth_insufficient_permissions");
        using var missing = await client.PutAsJsonAsync($"/api/v1/t/{unrelated.TenantId}/name", new { expectedMembershipId = owner, name });
        await ProblemDetailsAssert.HasCodeAsync(missing, 404, "not_found");
        using var ambiguous = await client.PutAsJsonAsync(path, new { expectedMembershipId = owner, tenantId = b.TenantId, name });
        Assert.Equal(HttpStatusCode.BadRequest, ambiguous.StatusCode);
        foreach (var invalid in new[] { " ", "name\nline", new string('x', 129) })
        {
            using var rejected = await client.PutAsJsonAsync(path, new { expectedMembershipId = owner, name = invalid });
            await ProblemDetailsAssert.HasCodeAsync(rejected, 400, "validation_failed");
        }

        await using var verify = _factory.CreateAdminContext();
        Assert.Equal("Workspace", verify.Set<Workspace>().Where(w => w.Id == a.TenantId).Select(w => w.Name).Single());
        using var saved = await client.PutAsJsonAsync(path, new { expectedMembershipId = owner, name });
        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        using var repeat = await client.PutAsJsonAsync(path, new { expectedMembershipId = owner, name });
        Assert.Equal(HttpStatusCode.NoContent, repeat.StatusCode);
        var receipt = verify.Set<WorkspaceAuditEvent>().Single(e => e.TenantId == a.TenantId);
        Assert.Equal(owner, receipt.ActorMembershipId);
        Assert.Equal("workspace.renamed", receipt.Action);
        Assert.False(verify.Set<WorkspaceAuditEvent>().Any(e => e.TenantId == b.TenantId || e.TenantId == unrelated.TenantId));
        Assert.Equal(name, verify.Set<Workspace>().Single(w => w.Id == a.TenantId).Name);
        Assert.Equal("Workspace", verify.Set<Workspace>().Single(w => w.Id == b.TenantId).Name);
        Assert.Equal("Workspace", verify.Set<Workspace>().Single(w => w.Id == unrelated.TenantId).Name);
    }

    [PostgresFact]
    public async Task AcceptOwnerOffer_UsesOnlyTheRecipientInbox_AndConsumesExactlyOnce()
    {
        var user = await _factory.CreateAccountAsync();
        var other = await _factory.CreateAccountAsync(operatorRole: true);
        var tenantId = Guid.NewGuid();
        var id = Guid.NewGuid();
        var now = TimeProvider.System.GetUtcNow().UtcDateTime;
        var path = $"/api/v1/account/workspaces/owner-offers/{id}/accept";
        await _factory.WriteAsync(db =>
        {
            db.Add(new Workspace { Id = tenantId, Name = "Studio", Status = WorkspaceStatus.Pending });
            db.AuditEvents.Add(new AuditEvent { Id = id, Action = "OwnerNominated", CreatedAt = now });
            db.Add(new WorkspaceOwnerOffer
            {
                TenantId = tenantId,
                UserId = user.UserId,
                Id = id,
                ExpiresAt = now.AddHours(1),
                ExpectedRevocationId = null,
                WorkspaceName = "Studio",
                Kind = OwnerOfferKind.FirstOwner
            });
        });

        using var peer = Client(other.Token);
        using var client = Client(user.Token);
        using var denied = await peer.PostAsync(path, null);
        await ProblemDetailsAssert.HasCodeAsync(denied, 404, "not_found");
        using var conflicting = await client.PostAsync($"{path}?tenantId={tenantId}", null);
        Assert.Equal(HttpStatusCode.BadRequest, conflicting.StatusCode);
        using var unexpected = await client.PostAsJsonAsync(path, new { tenantId });
        Assert.Equal(HttpStatusCode.BadRequest, unexpected.StatusCode);
        await AssertNotFoundAsync(user.Token, tenantId);
        using var accepted = await client.PostAsync(path, null);
        Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
        using var replay = await client.PostAsync(path, null);
        await ProblemDetailsAssert.HasCodeAsync(replay, 404, "not_found");
        await AssertNotFoundAsync(other.Token, tenantId);
        var access = await client.GetFromJsonAsync<JsonElement>($"/api/v1/t/{tenantId}/authority");
        Assert.True(access.GetProperty("isOwner").GetBoolean());
        await using var verify = _factory.CreateAdminContext();
        var receipt = verify.Set<WorkspaceAuditEvent>().Single(e => e.TenantId == tenantId);
        Assert.Equal(id, receipt.Id);
        Assert.Equal(access.GetProperty("membershipId").GetGuid(), receipt.ActorMembershipId);
    }

    [Fact]
    public async Task OwnerOffers_ShowOnlyLiveNominationsForTheVerifiedAccount_AndNeverGrantAccess()
    {
        const string path = "/api/v1/account/workspaces/owner-offers";
        var user = await _factory.CreateAccountAsync();
        var other = await _factory.CreateAccountAsync(operatorRole: true);
        var pending = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Pending);
        var expired = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Pending);
        var unrelated = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Pending);
        var now = TimeProvider.System.GetUtcNow().UtcDateTime;
        var id = Guid.NewGuid();
        await _factory.WriteAsync(db =>
        {
            foreach (var (workspace, recipient, offer, deadline) in new[]
            {
                (pending.TenantId, user.UserId, id, now.AddHours(1)),
                (expired.TenantId, user.UserId, Guid.NewGuid(), now.AddMinutes(-1)),
                (unrelated.TenantId, other.UserId, Guid.NewGuid(), now.AddHours(2))
            })
            {
                db.AuditEvents.Add(new AuditEvent { Id = offer, Action = "OwnerNominated", CreatedAt = now.AddHours(-2) });
                db.Add(new WorkspaceOwnerOffer
                {
                    TenantId = workspace,
                    UserId = recipient,
                    Id = offer,
                    ExpiresAt = deadline,
                    ExpectedRevocationId = null,
                    WorkspaceName = "Studio",
                    Kind = OwnerOfferKind.FirstOwner
                });
            }
        });

        using var client = Client(user.Token);
        using var response = await client.GetAsync(path);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var entry = Assert.Single((await response.Content.ReadFromJsonAsync<JsonElement[]>())!);
        Assert.Equal(6, entry.EnumerateObject().Count());
        Assert.False(entry.GetProperty("isTransfer").GetBoolean());
        Assert.Equal(id, entry.GetProperty("id").GetGuid());
        Assert.Equal(pending.TenantId, entry.GetProperty("tenantId").GetGuid());
        Assert.Equal("Studio", entry.GetProperty("name").GetString());
        Assert.False(entry.GetProperty("isRecovery").GetBoolean());
        Assert.True(entry.GetProperty("expiresAt").GetDateTime() > now);
        Assert.Empty((await client.GetFromJsonAsync<WorkspaceDestination[]>("/api/v1/account/workspaces"))!);
        await AssertNotFoundAsync(user.Token, pending.TenantId);
        using var peer = Client(other.Token);
        // An operator cannot use a peer nomination to acquire workspace ownership.
        Assert.Empty((await peer.GetFromJsonAsync<OwnershipOffer[]>(path))!);

        await _factory.WriteAsync(db => db.Users.Single(u => u.Id == user.UserId).EmailConfirmed = false);
        Assert.Empty((await client.GetFromJsonAsync<OwnershipOffer[]>(path))!);
        await _factory.WriteAsync(db =>
        {
            db.Users.Single(u => u.Id == user.UserId).EmailConfirmed = true;
            var incident = Guid.NewGuid();
            db.AuditEvents.Add(new AuditEvent { Id = incident, Action = AuditActions.AdminLockUser, CreatedAt = now });
            db.Add(new OwnershipRevocation { UserId = user.UserId, LockId = incident });
        });
        Assert.Empty((await client.GetFromJsonAsync<OwnershipOffer[]>(path))!);
    }

    [Fact]
    public async Task Directory_ShowsOnlyOwnDestinations_EvenForOperators_AndNeverReturnsGrants()
    {
        const string path = "/api/v1/account/workspaces";
        var account = await _factory.CreateAccountAsync(operatorRole: true);
        var other = await _factory.CreateAccountAsync();
        var a = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View);
        var b = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var unrelated = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var pending = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Pending);
        var suspended = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Suspended);
        await _factory.JoinAsync(unrelated.TenantId, other.UserId);
        await _factory.JoinAsync(pending.TenantId, account.UserId);
        await _factory.JoinAsync(suspended.TenantId, account.UserId);
        var ma = await _factory.JoinAsync(a.TenantId, account.UserId, a.RoleId);
        var mb = await _factory.JoinAsync(b.TenantId, account.UserId);
        await _factory.WriteAsync(db => db.Set<WorkspaceMembership>().Single(m => m.Id == mb).IsOwner = true);

        using var client = Client(account.Token);
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var entries = await response.Content.ReadFromJsonAsync<JsonElement[]>();
        Assert.NotNull(entries);
        Assert.Equal(new[] { a.TenantId, b.TenantId }.Order(), entries.Select(e => e.GetProperty("tenantId").GetGuid()));
        Assert.All(entries, e =>
        {
            Assert.Equal(3, e.EnumerateObject().Count());
            Assert.False(e.GetProperty("isSingleWorkspace").GetBoolean());
            Assert.Equal("Workspace", e.GetProperty("name").GetString());
        });

        await _factory.WriteAsync(db =>
        {
            db.Set<WorkspaceMembership>().Single(m => m.Id == ma).IsSuspended = true;
            var incident = Guid.NewGuid();
            db.AuditEvents.Add(new AuditEvent
            {
                Id = incident,
                Action = AuditActions.AdminLockUser,
                TargetEntityId = account.UserId,
                CreatedAt = TimeProvider.System.GetUtcNow().UtcDateTime
            });
            db.Add(new OwnershipRevocation { UserId = account.UserId, LockId = incident });
        });
        Assert.Empty((await client.GetFromJsonAsync<WorkspaceDestination[]>(path))!);
        using var second = Client(other.Token);
        Assert.Equal(unrelated.TenantId, Assert.Single((await second.GetFromJsonAsync<WorkspaceDestination[]>(path))!).TenantId);
        await _factory.WriteAsync(db => db.Set<UserSession>().Single(s => s.Id == account.SessionId).RevokedAt =
            TimeProvider.System.GetUtcNow().UtcDateTime);
        using var denied = await client.GetAsync(path);
        await ProblemDetailsAssert.HasCodeAsync(denied, 401, "auth_not_authenticated");
    }

    [PostgresFact]
    public async Task ApprovedOwner_GetsOnlyLiveLocalCatalog_WithoutAssignmentsOrCrossWorkspaceRights()
    {
        var a = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Users.Manage);
        var b = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View);
        var account = await _factory.CreateAccountAsync();
        var owner = await _factory.JoinAsync(a.TenantId, account.UserId);
        await _factory.JoinAsync(b.TenantId, account.UserId, b.RoleId);
        await _factory.WriteAsync(db => db.Set<WorkspaceMembership>().Single(m => m.Id == owner).IsOwner = true);
        using var client = Client(account.Token);
        var access = (await client.GetFromJsonAsync<WorkspaceAccess>(Authority(a.TenantId)))!;
        Assert.True(access.IsOwner && access.CanManageMembers);
        Assert.Equal(RolePermissionPolicy.WorkspaceGrants.Order(StringComparer.Ordinal), access.Permissions);
        Assert.Contains(AppPermissions.Assistant.Use, access.Permissions);
        Assert.DoesNotContain(AppPermissions.Users.Manage, access.Permissions);
        Assert.DoesNotContain("*", access.Permissions);
        Assert.Empty(access.Permissions.Intersect(AppPermissions.Platform));
        var ordinary = (await client.GetFromJsonAsync<WorkspaceAccess>(Authority(b.TenantId)))!;
        Assert.False(ordinary.IsOwner || ordinary.CanManageMembers);
        Assert.Equal([AppPermissions.Roles.View], ordinary.Permissions);

        await _factory.WriteAsync(db => db.Add(new WorkspaceRoleAssignment
        { TenantId = a.TenantId, MembershipId = owner, RoleId = a.RoleId }));
        Assert.Equal(access.Permissions, (await client.GetFromJsonAsync<WorkspaceAccess>(Authority(a.TenantId)))!.Permissions);
        await _factory.WriteAsync(db => db.Set<Workspace>().Single(w => w.Id == a.TenantId).Status = WorkspaceStatus.Suspended);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Authority(a.TenantId))).StatusCode);
        await _factory.WriteAsync(db =>
        {
            db.Set<Workspace>().Single(w => w.Id == a.TenantId).Status = WorkspaceStatus.Active;
            db.Set<WorkspaceMembership>().Single(m => m.Id == owner).IsSuspended = true;
        });
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Authority(a.TenantId))).StatusCode);
        Assert.Equal(ordinary.Permissions, (await client.GetFromJsonAsync<WorkspaceAccess>(Authority(b.TenantId)))!.Permissions);
    }

    [Fact]
    public async Task Authority_SameSessionAndDuplicateNames_ReturnOnlyTheSelectedMembership()
    {
        var a = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View,
            AppPermissions.Assistant.Use, AppPermissions.Users.Manage, _factory.InertStoredGrant);
        var b = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View);
        var account = await _factory.CreateAccountAsync(operatorRole: true);
        var ma = await _factory.JoinAsync(a.TenantId, account.UserId, a.RoleId);
        var mb = await _factory.JoinAsync(b.TenantId, account.UserId);
        using var client = Client(account.Token);
        var tabs = await Task.WhenAll(client.GetAsync(Authority(a.TenantId)), client.GetAsync(Authority(b.TenantId)));
        using var first = tabs[0];
        using var second = tabs[1];
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        Assert.True(first.Headers.CacheControl?.NoStore);
        Assert.True(second.Headers.CacheControl?.NoStore);
        var one = Assert.IsType<WorkspaceAccess>(await first.Content.ReadFromJsonAsync<WorkspaceAccess>());
        var two = Assert.IsType<WorkspaceAccess>(await second.Content.ReadFromJsonAsync<WorkspaceAccess>());
        Assert.Equal((a.TenantId, "Workspace", ma, false), (one.TenantId, one.Name, one.MembershipId, one.IsOwner));
        Assert.Equal((b.TenantId, "Workspace", mb, false), (two.TenantId, two.Name, two.MembershipId, two.IsOwner));
        Assert.Equal([AppPermissions.Assistant.Use, AppPermissions.Roles.View], one.Permissions);
        Assert.Empty(two.Permissions);

        await _factory.WriteAsync(db => db.Remove(db.Set<WorkspaceRoleAssignment>().Single(r => r.MembershipId == ma)));
        var refreshed = await client.GetFromJsonAsync<WorkspaceAccess>(Authority(a.TenantId));
        Assert.Empty(Assert.IsType<WorkspaceAccess>(refreshed).Permissions);
        await _factory.WriteAsync(db => db.Set<WorkspaceMembership>().Single(m => m.Id == ma).IsSuspended = true);
        var unknown = await NotFoundShapeAsync(client, "/unknown-resource");
        Assert.Equal(unknown, await NotFoundShapeAsync(client, Authority(a.TenantId)));
        Assert.Equal(unknown, await NotFoundShapeAsync(client, Authority(Guid.NewGuid())));
        using var conflict = await client.GetAsync(Authority(b.TenantId) + $"?tenantId={a.TenantId}");
        Assert.Equal(HttpStatusCode.BadRequest, conflict.StatusCode);
        Assert.Equal(mb, (await client.GetFromJsonAsync<WorkspaceAccess>(Authority(b.TenantId)))?.MembershipId);
    }

    private static string Authority(Guid id) => $"/api/v1/t/{id:D}/authority";

    [Fact]
    public async Task LiveSession_SurvivesSignInThrottleButNotAnAdministrativeLock()
    {
        var workspace = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var member = await _factory.CreateAccountAsync();
        await _factory.JoinAsync(workspace.TenantId, member.UserId);
        await _factory.WriteAsync(db =>
        {
            var user = db.Users.Single(u => u.Id == member.UserId);
            user.LockoutEnabled = true;
            user.LockoutEnd = TimeProvider.System.GetUtcNow().AddMinutes(5);
        });
        Assert.Equal(workspace.TenantId, (await ProbeAsync(member.Token, workspace.TenantId)).TenantId);

        // Leave the stamp and session untouched to exercise the independent request-time check.
        await _factory.WriteAsync(db =>
        {
            db.Users.Single(u => u.Id == member.UserId).LockoutEnd = null;
            var id = Guid.NewGuid();
            db.AuditEvents.Add(new AuditEvent
            {
                Id = id,
                Action = AuditActions.AdminLockUser,
                TargetEntityId = member.UserId,
                CreatedAt = TimeProvider.System.GetUtcNow().UtcDateTime
            });
            db.Add(new AdministrativeLock { UserId = member.UserId, LockId = id });
        });

        using var client = Client(member.Token);
        using var response = await client.GetAsync(Probe(workspace.TenantId));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [PostgresFact]
    public async Task SoleOwnerLock_ConcealsWorkspaceEvenAfterUnlock_WithoutAffectingOtherWorkspaces()
    {
        var a = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View);
        var b = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var member = await _factory.CreateAccountAsync();
        var membership = await _factory.JoinAsync(a.TenantId, member.UserId, a.RoleId);
        await _factory.JoinAsync(b.TenantId, member.UserId);
        var incident = Guid.NewGuid();
        await _factory.WriteAsync(db =>
        {
            var owner = db.Set<WorkspaceMembership>().Single(m => m.TenantId == a.TenantId && m.IsOwner);
            var user = db.Users.Single(u => u.Id == owner.UserId);
            user.LockoutEnabled = true;
            user.LockoutEnd = TimeProvider.System.GetUtcNow().AddMinutes(5);
        });
        Assert.Equal(a.TenantId, (await ProbeAsync(member.Token, a.TenantId, "roles")).TenantId);

        await _factory.WriteAsync(db =>
        {
            var owner = db.Set<WorkspaceMembership>().Single(m => m.TenantId == a.TenantId && m.IsOwner);
            db.AuditEvents.Add(new AuditEvent
            {
                Id = incident,
                Action = AuditActions.AdminLockUser,
                TargetEntityId = owner.UserId,
                CreatedAt = TimeProvider.System.GetUtcNow().UtcDateTime
            });
            db.Add(new AdministrativeLock { UserId = owner.UserId, LockId = incident });
            db.Add(new OwnershipRevocation { UserId = owner.UserId, LockId = incident });
        });

        using var client = Client(member.Token);
        var unknown = await NotFoundShapeAsync(client, "/unknown-resource");
        Assert.Equal(unknown, await NotFoundShapeAsync(client, Probe(a.TenantId, "roles")));
        Assert.Equal(unknown, await NotFoundShapeAsync(client, Authority(a.TenantId)));
        // Directory discovery sees only this account's membership, even while admission is frozen.
        const string directory = "/api/v1/account/workspaces";
        Assert.Contains((await client.GetFromJsonAsync<WorkspaceDestination[]>(directory))!, w => w.TenantId == a.TenantId);
        using var rejected = await client.PutAsJsonAsync($"/api/v1/t/{a.TenantId}/name",
            new { expectedMembershipId = membership, name = "Changed" });
        await ProblemDetailsAssert.HasCodeAsync(rejected, 404, "not_found");
        Assert.Equal(b.TenantId, (await ProbeAsync(member.Token, b.TenantId)).TenantId);
        await _factory.WriteAsync(db =>
        {
            var active = db.Set<AdministrativeLock>().Single(l => l.LockId == incident);
            db.Users.Single(u => u.Id == active.UserId).LockoutEnd = null;
            db.Remove(active);
        });
        await using var verify = _factory.CreateAdminContext();
        var ownerId = verify.Set<WorkspaceMembership>().Single(m => m.TenantId == a.TenantId && m.IsOwner).UserId;
        using var unlocked = Client((await _factory.SignInAsync(ownerId, TimeSpan.Zero)).Token);
        Assert.Empty((await unlocked.GetFromJsonAsync<WorkspaceDestination[]>(directory))!);
        Assert.False(verify.Set<WorkspaceAuditEvent>().Any(e => e.TenantId == a.TenantId));
        Assert.Equal(unknown, await NotFoundShapeAsync(client, Probe(a.TenantId)));
        Assert.Equal(b.TenantId, (await ProbeAsync(member.Token, b.TenantId)).TenantId);
    }

    [Fact]
    public async Task GeneratedGuidLink_RoundTripsToTheAdmittedWorkspace()
    {
        var workspace = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var member = await _factory.CreateAccountAsync();
        await _factory.JoinAsync(workspace.TenantId, member.UserId);
        var links = _factory.Services.GetRequiredService<LinkGenerator>();

        string? Link(Guid tenantId) => links.GetPathByAction(nameof(WorkspaceProbeController.Member),
            "WorkspaceProbe", new { tenantId });

        Assert.Null(Link(Guid.Empty));
        var path = Link(workspace.TenantId);
        Assert.Equal(Probe(workspace.TenantId), path);
        using var client = Client(member.Token);
        var response = await client.GetFromJsonAsync<WorkspaceProbe>(path, Json);
        Assert.Equal(workspace.TenantId, Assert.IsType<WorkspaceProbe>(response).TenantId);
    }

    [Fact]
    public async Task Member_UsesOnlyTheRoutedWorkspaceGrants()
    {
        // Stored grants outside the workspace allowlist, including the wildcard where the store accepts it, stay inert.
        var a = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active,
            AppPermissions.Roles.View, AppPermissions.Users.View, _factory.InertStoredGrant);
        var b = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Assistant.Use);
        var alice = await _factory.CreateAccountAsync();
        var carol = await _factory.CreateAccountAsync();
        await _factory.JoinAsync(a.TenantId, alice.UserId, a.RoleId);
        await _factory.JoinAsync(b.TenantId, alice.UserId);
        await _factory.JoinAsync(b.TenantId, carol.UserId, b.RoleId);

        Assert.Equal(new WorkspaceProbe(TenantScopeKind.Tenant, a.TenantId, false, false),
            await ProbeAsync(alice.Token, a.TenantId, "roles"));
        await AssertForbiddenAsync(alice.Token, a.TenantId, "assistant");

        // Membership alone admits; the same role name in B grants Alice nothing there.
        Assert.Equal(new WorkspaceProbe(TenantScopeKind.Tenant, b.TenantId, false, false),
            await ProbeAsync(alice.Token, b.TenantId));
        await AssertForbiddenAsync(alice.Token, b.TenantId, "roles");
        await AssertForbiddenAsync(alice.Token, b.TenantId, "assistant");

        Assert.Equal(b.TenantId, (await ProbeAsync(carol.Token, b.TenantId, "assistant")).TenantId);
        await AssertNotFoundAsync(carol.Token, a.TenantId);
        await AssertNotFoundAsync(carol.Token, a.TenantId, "roles");
    }

    [Fact]
    public async Task SharedCookie_ConcurrentRequestsKeepTheirOwnWorkspaceAndObserveRevocation()
    {
        var a = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View);
        var b = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Assistant.Use);
        var member = await _factory.CreateAccountAsync();
        var membership = await _factory.JoinAsync(a.TenantId, member.UserId, a.RoleId);
        await _factory.JoinAsync(b.TenantId, member.UserId, b.RoleId);

        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("Cookie", $"{CookieNames.AccessToken}={member.Token}");

        async Task CheckAsync(Guid workspace, string action, HttpStatusCode expected)
        {
            using var response = await client.GetAsync(Probe(workspace, action));
            Assert.Equal(expected, response.StatusCode);
            if (expected == HttpStatusCode.OK)
            {
                Assert.Equal(new WorkspaceProbe(TenantScopeKind.Tenant, workspace, false, false),
                    await response.Content.ReadFromJsonAsync<WorkspaceProbe>(Json));
            }
        }

        await Task.WhenAll(
            CheckAsync(a.TenantId, "roles", HttpStatusCode.OK),
            CheckAsync(b.TenantId, "roles", HttpStatusCode.Forbidden),
            CheckAsync(a.TenantId, "assistant", HttpStatusCode.Forbidden),
            CheckAsync(b.TenantId, "assistant", HttpStatusCode.OK));

        await _factory.WriteAsync(db => db.Set<WorkspaceMembership>().Single(m => m.Id == membership).IsSuspended = true);
        await Task.WhenAll(
            CheckAsync(a.TenantId, "roles", HttpStatusCode.NotFound),
            CheckAsync(b.TenantId, "assistant", HttpStatusCode.OK));

        await _factory.WriteAsync(db =>
            db.Set<UserSession>().Single(s => s.Id == member.SessionId).RevokedAt = TimeProvider.System.GetUtcNow().UtcDateTime);
        await Task.WhenAll(
            CheckAsync(a.TenantId, "roles", HttpStatusCode.Unauthorized),
            CheckAsync(b.TenantId, "assistant", HttpStatusCode.Unauthorized));
    }

    [Fact]
    public async Task OperatorWildcard_NeverAuthorizesWorkspaceWork()
    {
        var a = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View, AppPermissions.Assistant.Use);
        var b = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View);
        var op = await _factory.CreateAccountAsync(operatorRole: true);
        await _factory.JoinAsync(a.TenantId, op.UserId);

        // Control: an account action outside the workspace carries no global authority either, operator or not.
        using var client = Client(op.Token);
        Assert.Equal(new WorkspaceProbe(TenantScopeKind.Account, null, false, false),
            await client.GetFromJsonAsync<WorkspaceProbe>(WorkspaceProbeController.ControlPath, Json));

        Assert.Equal(new WorkspaceProbe(TenantScopeKind.Tenant, a.TenantId, false, false), await ProbeAsync(op.Token, a.TenantId));
        await AssertForbiddenAsync(op.Token, a.TenantId, "roles");
        await AssertForbiddenAsync(op.Token, a.TenantId, "assistant");
        await AssertNotFoundAsync(op.Token, b.TenantId);
        await AssertNotFoundAsync(op.Token, b.TenantId, "roles");
    }

    [Fact]
    public async Task Denials_ReadLikeAnUnknownRoute()
    {
        var active = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View);
        var pending = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Pending, AppPermissions.Roles.View);
        var suspended = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Suspended, AppPermissions.Roles.View);
        var member = await _factory.CreateAccountAsync();
        var outsider = await _factory.CreateAccountAsync();
        var suspendedMember = await _factory.CreateAccountAsync();
        foreach (var tenant in new[] { active, pending, suspended })
        {
            await _factory.JoinAsync(tenant.TenantId, member.UserId, tenant.RoleId);
        }

        var membership = await _factory.JoinAsync(active.TenantId, suspendedMember.UserId, active.RoleId);
        await _factory.WriteAsync(db => db.Set<WorkspaceMembership>().Single(m => m.Id == membership).IsSuspended = true);

        using var anonymous = _factory.CreateClient();
        var expected = await NotFoundShapeAsync(anonymous, "/unknown-resource");
        var id = active.TenantId.ToString("D");
        var denials = new (string Token, string Path)[]
        {
            (member.Token, Probe(pending.TenantId, "roles")),
            (member.Token, Probe(suspended.TenantId, "roles")),
            (member.Token, Probe(Guid.NewGuid(), "roles")),
            (outsider.Token, Probe(active.TenantId, "roles")),
            (suspendedMember.Token, Probe(active.TenantId)),
            // Only the canonical spelling matches the route.
            (member.Token, $"/api/v1/t/{{{id}}}/probe"),
            (member.Token, $"/api/v1/t/{active.TenantId:N}/probe"),
            (member.Token, $"/api/v1/t/{Guid.Empty:D}/probe")
        };

        if (id.ToUpperInvariant() != id)
        {
            using var client = Client(member.Token);
            Assert.Equal(expected, await NotFoundShapeAsync(client, $"/api/v1/t/{id.ToUpperInvariant()}/probe"));
        }

        foreach (var (token, path) in denials)
        {
            using var client = Client(token);
            Assert.Equal(expected, await NotFoundShapeAsync(client, path));
        }

        Assert.Equal(active.TenantId, (await ProbeAsync(member.Token, active.TenantId, "roles")).TenantId);
    }

    [PostgresFact]
    public async Task TwoHosts_WithIndependentPools_SeeRevocationsWithoutReplacingTheToken()
    {
        var user = await _factory.CreateAccountAsync(operatorRole: true);
        var a = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View);
        var b = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Assistant.Use);
        var membership = await _factory.JoinAsync(a.TenantId, user.UserId, a.RoleId);
        await _factory.JoinAsync(b.TenantId, user.UserId, b.RoleId);
        using var first = Client(user.Token);
        using var second = _factory.CreateReplicaClient();
        second.DefaultRequestHeaders.Authorization = new("Bearer", user.Token);

        async Task Both(string path, HttpStatusCode expected)
        {
            await Task.WhenAll(new[] { first, second }.Select(async client =>
            {
                using var response = await client.GetAsync(path);
                Assert.Equal(expected, response.StatusCode);
            }));
        }

        await Both(WorkspaceProbeController.PlatformPath, HttpStatusCode.OK);
        await Both(Probe(a.TenantId, "roles"), HttpStatusCode.OK);
        await Both(Probe(b.TenantId, "roles"), HttpStatusCode.Forbidden);
        await Both(Probe(b.TenantId, "assistant"), HttpStatusCode.OK);

        // Independent, committed changes with no cache invalidation or security stamp update.
        await _factory.WriteAsync(db => db.Remove(db.UserRoles.Single(r => r.UserId == user.UserId)));
        await Both(WorkspaceProbeController.PlatformPath, HttpStatusCode.Forbidden);
        await Both(Probe(a.TenantId, "roles"), HttpStatusCode.OK);
        await _factory.WriteAsync(db => db.Remove(db.Set<WorkspaceRoleAssignment>().Single(r => r.MembershipId == membership)));
        await Both(Probe(a.TenantId, "roles"), HttpStatusCode.Forbidden);
        await Both(Probe(a.TenantId), HttpStatusCode.OK);
        await _factory.WriteAsync(db => db.Set<WorkspaceMembership>().Single(m => m.Id == membership).IsSuspended = true);
        await Both(Probe(a.TenantId), HttpStatusCode.NotFound);
        await Both(Probe(b.TenantId, "assistant"), HttpStatusCode.OK);

        await _factory.WriteAsync(db => db.Set<UserSession>().Single(s => s.Id == user.SessionId).RevokedAt =
            TimeProvider.System.GetUtcNow().UtcDateTime);
        await Both(Probe(b.TenantId, "assistant"), HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task CommittedChanges_ApplyToTheNextRequestWithoutANewToken()
    {
        var a = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View);
        var alice = await _factory.CreateAccountAsync();
        var membership = await _factory.JoinAsync(a.TenantId, alice.UserId, a.RoleId);
        await ProbeAsync(alice.Token, a.TenantId, "roles");
        await AssertForbiddenAsync(alice.Token, a.TenantId, "assistant");

        // Grant added after the token was issued.
        await _factory.WriteAsync(db => db.Add(new WorkspaceRolePermission
        {
            TenantId = a.TenantId,
            RoleId = a.RoleId,
            Permission = AppPermissions.Assistant.Use
        }));
        await ProbeAsync(alice.Token, a.TenantId, "assistant");

        // Role removed: the stale grant is gone, membership still admits.
        await _factory.WriteAsync(db => db.Remove(db.Set<WorkspaceRoleAssignment>().Single(r => r.MembershipId == membership)));
        await AssertForbiddenAsync(alice.Token, a.TenantId, "roles");
        await AssertForbiddenAsync(alice.Token, a.TenantId, "assistant");
        await ProbeAsync(alice.Token, a.TenantId);

        await _factory.WriteAsync(db => db.Set<WorkspaceMembership>().Single(m => m.Id == membership).IsSuspended = true);
        await AssertNotFoundAsync(alice.Token, a.TenantId);
        await _factory.WriteAsync(db => db.Set<WorkspaceMembership>().Single(m => m.Id == membership).IsSuspended = false);
        await ProbeAsync(alice.Token, a.TenantId);
        await _factory.WriteAsync(db => db.Set<Workspace>().Single(w => w.Id == a.TenantId).Status = WorkspaceStatus.Suspended);
        await AssertNotFoundAsync(alice.Token, a.TenantId);
    }

    [Fact]
    public async Task RevokedSessionAndAnonymous_GetTheNormalChallengeBeforeAdmission()
    {
        var a = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View);
        var alice = await _factory.CreateAccountAsync();
        await _factory.JoinAsync(a.TenantId, alice.UserId, a.RoleId);
        await ProbeAsync(alice.Token, a.TenantId, "roles");

        using var anonymous = _factory.CreateClient();
        foreach (var path in new[] { Probe(a.TenantId), Probe(a.TenantId, "roles"), Probe(a.TenantId) + "?tenantId=" + a.TenantId })
        {
            using var response = await anonymous.GetAsync(path);
            await ProblemDetailsAssert.HasCodeAsync(response, 401, "auth_not_authenticated");
        }

        await _factory.WriteAsync(db => db.Set<UserSession>().Single(s => s.Id == alice.SessionId).RevokedAt = TimeProvider.System.GetUtcNow().UtcDateTime);
        using var client = Client(alice.Token);
        using var revoked = await client.GetAsync(Probe(a.TenantId, "roles"));
        await ProblemDetailsAssert.HasCodeAsync(revoked, 401, "auth_not_authenticated");
    }

    [Fact]
    public async Task CompetingSelectors_AreRejectedBeforeMembershipIsRead()
    {
        var a = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View);
        var b = await _factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View);
        var alice = await _factory.CreateAccountAsync();
        await _factory.JoinAsync(a.TenantId, alice.UserId, a.RoleId);
        await _factory.JoinAsync(b.TenantId, alice.UserId, b.RoleId);
        using var client = Client(alice.Token);
        var path = Probe(a.TenantId, "roles");

        foreach (var query in new[] { $"tenantId={a.TenantId}", $"tenantId={b.TenantId}", $"workspaceId={b.TenantId}", "TENANTID=", "WorkspaceId", "tenantId=1&tenantId=2", "workspace%49d=" })
        {
            using var response = await client.GetAsync($"{path}?{query}");
            await ProblemDetailsAssert.HasCodeAsync(response, 400, "bad_request");
        }

        var outsider = await _factory.CreateAccountAsync();
        using var other = Client(outsider.Token);
        using var conflicting = await other.GetAsync($"{path}?tenantId={b.TenantId}");
        await ProblemDetailsAssert.HasCodeAsync(conflicting, 400, "bad_request");
        await AssertNotFoundAsync(outsider.Token, a.TenantId, "roles");

        foreach (var header in new[] { "X-Tenant-Id", "x-workspace-id" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            request.Headers.Add(header, b.TenantId.ToString());
            using var response = await client.SendAsync(request);
            await ProblemDetailsAssert.HasCodeAsync(response, 400, "bad_request");
        }

        Assert.Equal(a.TenantId, (await ProbeAsync(alice.Token, a.TenantId, "roles")).TenantId);
    }

    private static string Probe(Guid tenantId, string? action = null) =>
        $"/api/v1/t/{tenantId:D}/probe" + (action is null ? "" : "/" + action);

    private HttpClient Client(string token)
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }

    private async Task<WorkspaceProbe> ProbeAsync(string token, Guid tenantId, string? action = null)
    {
        using var client = Client(token);
        using var response = await client.GetAsync(Probe(tenantId, action));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return Assert.IsType<WorkspaceProbe>(await response.Content.ReadFromJsonAsync<WorkspaceProbe>(Json));
    }

    private async Task AssertForbiddenAsync(string token, Guid tenantId, string action)
    {
        using var client = Client(token);
        using var response = await client.GetAsync(Probe(tenantId, action));
        await ProblemDetailsAssert.HasCodeAsync(response, 403, "auth_insufficient_permissions");
    }

    private async Task AssertNotFoundAsync(string token, Guid tenantId, string? action = null)
    {
        using var client = Client(token);
        using var response = await client.GetAsync(Probe(tenantId, action));
        await ProblemDetailsAssert.HasCodeAsync(response, 404, "not_found");
    }

    /// <summary>Compare the media type and problem details except for the echoed path and trace ID.</summary>
    private static async Task<string> NotFoundShapeAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<Dictionary<string, JsonElement>>();
        Assert.NotNull(body);
        body.Remove("instance");
        body.Remove("traceId");
        var headers = response.Content.Headers.ContentType?.MediaType;
        return headers + " " + JsonSerializer.Serialize(body.OrderBy(p => p.Key, StringComparer.Ordinal));
    }
}
