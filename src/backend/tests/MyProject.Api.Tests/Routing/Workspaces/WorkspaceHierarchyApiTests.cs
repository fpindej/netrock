using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Audit.Models;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Application.Tenancy.Members;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.WebApi.Features.Workspaces.Dtos;
using MyProject.WebApi.Features.Workspaces.Dtos.Invitations;
using MyProject.WebApi.Features.Workspaces.Dtos.Members;
using MyProject.WebApi.Features.Workspaces.Dtos.WorkspaceRoles;

namespace MyProject.Api.Tests.Routing.Workspaces;

/// <summary>Signed requests under forced row security. The read decisions and writes must agree.</summary>
public sealed class WorkspaceHierarchyApiTests(WorkspaceAdmissionFactory factory) : IClassFixture<WorkspaceAdmissionFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private const string Manage = AppPermissions.WorkspaceMembers.Manage;

    [PostgresFact]
    public async Task Delegate_OnlyManagesLowerMembersAndRoles_WithinTheGrantingLevelAndWorkspace()
    {
        var manager = await factory.CreateAccountAsync(operatorRole: true);
        var target = await factory.CreateAccountAsync();
        var a = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active, Manage, AppPermissions.Roles.View);
        var b = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View, AppPermissions.Roles.Manage);
        var actor = await factory.JoinAsync(a.TenantId, manager.UserId, a.RoleId);
        var member = await factory.JoinAsync(a.TenantId, target.UserId);
        var elsewhere = await factory.JoinAsync(b.TenantId, manager.UserId, b.RoleId);
        var other = await factory.JoinAsync(b.TenantId, target.UserId, b.RoleId);
        var low = await RoleAsync(a.TenantId, "Support staff", 0, AppPermissions.Roles.View);
        var peer = await RoleAsync(a.TenantId, "Peer", 10);
        var high = await RoleAsync(a.TenantId, "High", 20, AppPermissions.Assistant.Use);
        var unheld = await RoleAsync(a.TenantId, "Private", 1, AppPermissions.Assistant.Use);
        var delegateRole = await RoleAsync(a.TenantId, "Assistant manager", 1, Manage);
        await AssignAsync(a.TenantId, actor, high);
        var weak = await RoleAsync(a.TenantId, "Limited manager", 1, Manage, AppPermissions.Assistant.Use);
        await AssignAsync(a.TenantId, actor, weak);

        using var client = SignedIn(manager.Token);
        var root = $"/api/v1/t/{a.TenantId}";
        var path = $"{root}/members/{member}";
        var catalog = await CatalogAsync(client, root);
        Assert.False(catalog.CanManage);
        Assert.Empty(catalog.GrantablePermissions);
        Assert.Null(catalog.Roles.Single(r => r.Id == low).AssignmentLock);
        Assert.Equal(WorkspaceManagementLock.Level, catalog.Roles.Single(r => r.Id == peer).AssignmentLock);
        Assert.Equal(WorkspaceManagementLock.Grants, catalog.Roles.Single(r => r.Id == unheld).AssignmentLock);
        Assert.Equal(WorkspaceManagementLock.Delegation, catalog.Roles.Single(r => r.Id == delegateRole).AssignmentLock);
        var members = (await client.GetFromJsonAsync<WorkspaceMembersResponse>($"{root}/members", Json))!;
        var owner = members.Items.Single(m => m.IsOwner);
        Assert.False(owner.CanManage);
        Assert.Equal(WorkspaceManagementLock.Self, members.Items.Single(m => m.MembershipId == actor).LockReason);
        Assert.True(members.Items.Single(m => m.MembershipId == member).CanManage);
        Assert.DoesNotContain(members.Items, m => m.MembershipId == other);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/v1/t/{b.TenantId}/members")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{root}/invitations")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{root}/ownership-transfers")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{root}/roles/{low}/placements")).StatusCode);
        var move = new PositionWorkspaceRoleRequest(actor, catalog.Revision, peer, RolePlacement.SameAs);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"{root}/roles/{low}/position", move, Json)).StatusCode);
        var edit = new SetWorkspaceGrantsRequest(actor, new ExpectedWorkspaceRole("Support staff", [AppPermissions.Roles.View], 0), [Manage]);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"{root}/roles/{low}/permissions", edit)).StatusCode);

        var empty = new ExpectedWorkspaceMember([], false, catalog.Revision);
        var assign = new SetMemberRolesRequest(actor, empty, [low]);
        foreach (var id in new[] { actor, owner.MembershipId })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"{root}/members/{id}/roles", assign)).StatusCode);
        }
        foreach (var id in new[] { peer, high, unheld, delegateRole, a.RoleId })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"{path}/roles", assign with { RoleIds = [low, id] })).StatusCode);
        }
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsJsonAsync($"{path}/roles", assign with { RoleIds = [b.RoleId] })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"{path}/roles", assign with { ExpectedMembershipId = elsewhere })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync($"{path}/remove", new RemoveWorkspaceMemberRequest(actor, empty))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"{path}/roles", assign with { Expected = new([], false) })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"{path}/roles", assign)).StatusCode);

        // A lost response can be retried. Holder counts are not catalog edits.
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"{path}/roles", assign)).StatusCode);
        var state = new ExpectedWorkspaceMember([low], false, (await CatalogAsync(client, root)).Revision);
        var suspend = new SetMemberSuspensionRequest(actor, state, true);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"{path}/suspension", suspend)).StatusCode);
        var resume = new SetMemberSuspensionRequest(actor, state with { IsSuspended = true }, false);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"{path}/suspension", resume)).StatusCode);

        await factory.WriteAsync(db => db.Set<WorkspaceRole>().Single(r => r.Id == low).Rank = 2);
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"{path}/suspension", suspend)).StatusCode);
        await AssignAsync(a.TenantId, member, peer);
        var elevated = (await client.GetFromJsonAsync<WorkspaceMembersResponse>($"{root}/members", Json))!.Items.Single(m => m.MembershipId == member);
        Assert.False(elevated.CanManage);
        Assert.Equal(WorkspaceManagementLock.Level, elevated.LockReason);
        var current = new ExpectedWorkspaceMember([peer, low], false, (await CatalogAsync(client, root)).Revision);
        await ProblemDetailsAssert.HasCodeAsync(await client.PutAsJsonAsync($"{path}/roles", new SetMemberRolesRequest(actor, current, [])),
            403, "workspace_level_protected");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"{path}/suspension", suspend with { Expected = current })).StatusCode);
        await factory.WriteAsync(db =>
        {
            db.Set<WorkspaceRole>().Single(r => r.Id == a.RoleId).Rank = 0;
            db.Set<WorkspaceRole>().Single(r => r.Id == weak).Rank = 0;
        });
        Assert.False((await client.GetFromJsonAsync<WorkspaceAccessResponse>($"{root}/authority"))!.CanManageMembers);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{root}/members")).StatusCode);
        await using var verify = factory.CreateAdminContext();
        Assert.Equal(3, verify.Set<WorkspaceAuditEvent>().Count(e => e.TenantId == a.TenantId && e.ActorMembershipId == actor && e.TargetId == member));
        Assert.False(verify.Set<WorkspaceAuditEvent>().Any(e => e.TenantId == b.TenantId));
        Assert.True(verify.Set<WorkspaceRoleAssignment>().Any(r => r.MembershipId == other && r.RoleId == b.RoleId));
    }

    [PostgresFact]
    public async Task Owner_MovesRelativeToLocalPeers_StaleEditsAndInvitationFailClosed()
    {
        var owner = await factory.CreateAccountAsync();
        var user = await factory.CreateAccountAsync();
        var a = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active, Manage);
        var b = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var actor = await factory.JoinAsync(a.TenantId, owner.UserId);
        var email = $"{user.UserId:N}@example.com";
        await factory.WriteAsync(db =>
        {
            db.Set<WorkspaceMembership>().Single(m => m.Id == actor).IsOwner = true;
            var account = db.Users.Single(u => u.Id == user.UserId);
            account.Email = email;
            account.NormalizedEmail = email.ToUpperInvariant();
        });
        using var admin = SignedIn(owner.Token);
        var root = $"/api/v1/t/{a.TenantId}";
        var path = $"{root}/roles/{a.RoleId}";
        var anchor = await RoleAsync(a.TenantId, "Anchor", 1);
        var tied = await RoleAsync(a.TenantId, "Peer", 1);
        var catalog = await CatalogAsync(admin, root);
        var invite = new InviteWorkspaceMemberRequest(actor, email, a.RoleId, catalog.Revision);
        using var issued = await admin.PostAsJsonAsync($"{root}/invitations", invite);
        Assert.Equal(HttpStatusCode.Created, issued.StatusCode);
        var invitation = (await issued.Content.ReadFromJsonAsync<WorkspaceInvitationIssuedResponse>())!;
        var options = (await admin.GetFromJsonAsync<WorkspaceRolePlacementsResponse>($"{path}/placements", Json))!;
        Assert.Equal(catalog.Revision, options.Revision);
        Assert.Contains(options.Options, o => o.CanPlace && o.Placement == RolePlacement.SameAs && o.AnchorRoleId == anchor);
        var move = new PositionWorkspaceRoleRequest(actor, catalog.Revision, anchor, RolePlacement.SameAs);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync($"{path}/position", move with { AnchorRoleId = b.RoleId }, Json)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync($"{path}/position", move with { AnchorRoleId = a.RoleId }, Json)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"{path}/position", move, Json)).StatusCode);
        var after = await CatalogAsync(admin, root);
        Assert.All(after.Roles, r => Assert.Equal(1, r.Rank));
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync($"{path}/position", move, Json)).StatusCode);
        var rename = new RenameWorkspaceRoleRequest(actor, new ExpectedWorkspaceRole("Support", [Manage], 10), "Stale");
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync($"{path}/name", rename)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync($"{root}/invitations", invite)).StatusCode);
        using var recipient = SignedIn(user.Token);
        using var accept = await recipient.PostAsJsonAsync($"/api/v1/account/workspaces/invitations/{invitation.Id}/accept",
            new AcceptWorkspaceInvitationRequest(a.TenantId, a.RoleId));
        Assert.Equal(HttpStatusCode.NotFound, accept.StatusCode);

        // No integer between 0 and 1. Shift both peers together and audit every affected role.
        var below = move with { Placement = RolePlacement.Below, ExpectedRevision = after.Revision };
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"{path}/position", below, Json)).StatusCode);
        var final = await CatalogAsync(admin, root);
        Assert.Equal(1, final.Roles.Single(r => r.Id == a.RoleId).Rank);
        Assert.All(final.Roles.Where(r => r.Id == anchor || r.Id == tied), r => Assert.Equal(2, r.Rank));
        await using var verify = factory.CreateAdminContext();
        Assert.Equal(4, verify.Set<WorkspaceAuditEvent>().Count(e => e.Action == "workspace_role.repositioned" && e.TenantId == a.TenantId));
        Assert.False(verify.Set<WorkspaceMembership>().Any(m => m.TenantId == a.TenantId && m.UserId == user.UserId));
        Assert.Equal(10, verify.Set<WorkspaceRole>().Single(r => r.Id == b.RoleId).Rank);
    }

    [PostgresFact]
    public async Task Delegate_CannotDisruptTransferOrRecovery_AndLosesAuthorityWhenUnverified()
    {
        var owner = await factory.CreateAccountAsync();
        var manager = await factory.CreateAccountAsync();
        var recipient = await factory.CreateAccountAsync();
        var a = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active, Manage);
        var actor = await factory.JoinAsync(a.TenantId, owner.UserId);
        var adminId = await factory.JoinAsync(a.TenantId, manager.UserId, a.RoleId);
        var member = await factory.JoinAsync(a.TenantId, recipient.UserId);
        var role = await RoleAsync(a.TenantId, "Staff", 0);
        await factory.WriteAsync(db => db.Set<WorkspaceMembership>().Single(m => m.Id == actor).IsOwner = true);
        using var admin = SignedIn((await factory.SignInAsync(owner.UserId, TimeSpan.FromMinutes(1))).Token);
        using var client = SignedIn(manager.Token);
        var root = $"/api/v1/t/{a.TenantId}";
        var path = $"{root}/members/{member}";
        var revision = (await CatalogAsync(client, root)).Revision;
        var empty = new ExpectedWorkspaceMember([], false, revision);
        var suspension = new SetMemberSuspensionRequest(adminId, empty, true);
        using var offer = await admin.PostAsJsonAsync($"{root}/ownership-transfers", new OfferOwnershipTransferRequest(actor, member, null));
        Assert.Equal(HttpStatusCode.Created, offer.StatusCode);
        var receipt = (await offer.Content.ReadFromJsonAsync<OwnershipTransferReceiptResponse>())!;
        Assert.False(await CanManageAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"{path}/suspension", suspension)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"{path}/roles", new SetMemberRolesRequest(adminId, empty, [role]))).StatusCode);
        using var withdrawal = await admin.PostAsJsonAsync($"{root}/ownership-transfers/{receipt.Id}/withdraw", new WithdrawOwnershipTransferRequest(actor));
        Assert.Equal(HttpStatusCode.NoContent, withdrawal.StatusCode);
        Assert.True(await CanManageAsync());
        var pause = suspension with { ExpectedMembershipId = actor };
        var resume = new SetMemberSuspensionRequest(adminId, empty with { IsSuspended = true }, false);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"{path}/suspension", pause)).StatusCode);
        Assert.False(await CanManageAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"{path}/suspension", resume)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"{path}/suspension", resume with { ExpectedMembershipId = actor })).StatusCode);
        Assert.True(await CanManageAsync());
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"{path}/suspension", suspension)).StatusCode);

        await factory.WriteAsync(db => db.Add(new WorkspaceAuditEvent
        {
            TenantId = a.TenantId,
            Id = Guid.NewGuid(),
            ActorMembershipId = actor,
            TargetId = member,
            OccurredAt = TimeProvider.System.GetUtcNow().UtcDateTime,
            Action = "workspace.owner_replaced"
        }));
        Assert.False(await CanManageAsync());
        var restore = new SetMemberSuspensionRequest(adminId, empty with { IsSuspended = true }, false);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PutAsJsonAsync($"{path}/suspension", restore)).StatusCode);
        await factory.WriteAsync(db => db.Users.Single(u => u.Id == manager.UserId).EmailConfirmed = false);
        Assert.False((await client.GetFromJsonAsync<WorkspaceAccessResponse>($"{root}/authority"))!.CanManageMembers);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{root}/members")).StatusCode);

        // Platform recovery can only nominate a replacement when no owner is recoverable.
        // Even a verified delegate loses access throughout that window.
        await factory.WriteAsync(db =>
        {
            db.Users.Single(u => u.Id == manager.UserId).EmailConfirmed = true;
            foreach (var m in db.Set<WorkspaceMembership>().Where(m => m.TenantId == a.TenantId && m.IsOwner))
            {
                m.IsSuspended = true;
            }
        });
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"{root}/members")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsJsonAsync($"{path}/suspension", restore)).StatusCode);

        async Task<bool> CanManageAsync() =>
            (await client.GetFromJsonAsync<WorkspaceMembersResponse>($"{root}/members", Json))!.Items.Single(m => m.MembershipId == member).CanManage;
    }

    [PostgresFact]
    public async Task Delegation_AfterAccountLock_NeedsNewAssignmentEvenWhenAnotherRoleIsGranted()
    {
        var owner = await factory.CreateAccountAsync();
        var manager = await factory.CreateAccountAsync();
        var a = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View);
        var actor = await factory.JoinAsync(a.TenantId, owner.UserId);
        var member = await factory.JoinAsync(a.TenantId, manager.UserId, a.RoleId);
        var basic = await RoleAsync(a.TenantId, "Basic", 0);
        await factory.WriteAsync(db => db.Set<WorkspaceMembership>().Single(m => m.Id == actor).IsOwner = true);
        using var admin = SignedIn(owner.Token);
        using var client = SignedIn(manager.Token);
        var root = $"/api/v1/t/{a.TenantId}";
        var catalog = await CatalogAsync(admin, root);
        var expected = new ExpectedWorkspaceRole("Support", [AppPermissions.Roles.View], 10, catalog.Revision);
        var grant = new SetWorkspaceGrantsRequest(actor, expected, [AppPermissions.Roles.View, Manage]);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"{root}/roles/{a.RoleId}/permissions", grant)).StatusCode);
        Assert.True((await client.GetFromJsonAsync<WorkspaceAccessResponse>($"{root}/authority"))!.CanManageMembers);
        var b = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active, Manage);
        var otherOwner = await factory.JoinAsync(b.TenantId, owner.UserId);
        var second = $"/api/v1/t/{b.TenantId}";
        var email = $"{manager.UserId:N}@example.com";
        var incident = Guid.NewGuid();
        await factory.WriteAsync(db =>
        {
            db.Set<WorkspaceMembership>().Single(m => m.Id == otherOwner).IsOwner = true;
            var user = db.Users.Single(u => u.Id == manager.UserId);
            user.Email = email;
            user.NormalizedEmail = email.ToUpperInvariant();
            db.AuditEvents.Add(new AuditEvent
            {
                Id = incident,
                Action = AuditActions.AdminLockUser,
                TargetEntityId = manager.UserId,
                CreatedAt = TimeProvider.System.GetUtcNow().UtcDateTime
            });
            db.Add(new AdministrativeLock { UserId = manager.UserId, LockId = incident });
            db.Add(new OwnershipRevocation { UserId = manager.UserId, LockId = incident });
        });
        Assert.False((await client.GetAsync($"{root}/members")).IsSuccessStatusCode);
        var invitation = new InviteWorkspaceMemberRequest(otherOwner, email, b.RoleId, (await CatalogAsync(admin, second)).Revision);
        using var issued = await admin.PostAsJsonAsync($"{second}/invitations", invitation);
        Assert.Equal(HttpStatusCode.Created, issued.StatusCode);
        var id = (await issued.Content.ReadFromJsonAsync<WorkspaceInvitationIssuedResponse>())!.Id;
        await factory.WriteAsync(db => db.Remove(db.Set<AdministrativeLock>().Single(l => l.UserId == manager.UserId)));
        using var accept = await client.PostAsJsonAsync($"/api/v1/account/workspaces/invitations/{id}/accept",
            new AcceptWorkspaceInvitationRequest(b.TenantId, b.RoleId));
        Assert.Equal(HttpStatusCode.NotFound, accept.StatusCode);
        var access = (await client.GetFromJsonAsync<WorkspaceAccessResponse>($"{root}/authority"))!;
        Assert.False(access.CanManageMembers);
        Assert.Equal([AppPermissions.Roles.View], access.Permissions);
        var revision = (await CatalogAsync(admin, root)).Revision;
        await ChangeAsync([a.RoleId], [a.RoleId, basic]);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"{root}/members")).StatusCode);
        await ChangeAsync([a.RoleId, basic], [basic]);
        await ChangeAsync([basic], [a.RoleId, basic]);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"{root}/members")).StatusCode);

        async Task ChangeAsync(Guid[] before, Guid[] after)
        {
            var request = new SetMemberRolesRequest(actor, new ExpectedWorkspaceMember(before, false, revision), after);
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"{root}/members/{member}/roles", request)).StatusCode);
        }
    }

    private HttpClient SignedIn(string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }

    private static async Task<WorkspaceRolesResponse> CatalogAsync(HttpClient client, string root) =>
        (await client.GetFromJsonAsync<WorkspaceRolesResponse>($"{root}/roles", Json))!;

    private async Task<Guid> RoleAsync(Guid tenantId, string name, int rank, params string[] permissions)
    {
        var id = Guid.NewGuid();
        await factory.WriteAsync(db =>
        {
            db.Add(new WorkspaceRole { TenantId = tenantId, Id = id, Name = name, NormalizedName = name.ToUpperInvariant(), Rank = rank });
            db.AddRange(permissions.Select(p => new WorkspaceRolePermission { TenantId = tenantId, RoleId = id, Permission = p }));
        });
        return id;
    }

    private Task AssignAsync(Guid tenantId, Guid membershipId, Guid roleId) =>
        factory.WriteAsync(db => db.Add(new WorkspaceRoleAssignment { TenantId = tenantId, MembershipId = membershipId, RoleId = roleId }));
}
