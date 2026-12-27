using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.WebApi.Features.Workspaces.Dtos;
using MyProject.WebApi.Features.Workspaces.Dtos.Invitations;

namespace MyProject.Api.Tests.Routing.Workspaces;

/// <summary>Invitation issuance and explicit consent under independent authenticated sessions.</summary>
public sealed class WorkspaceInvitationApiTests(WorkspaceAdmissionFactory factory) : IClassFixture<WorkspaceAdmissionFactory>
{
    private const string Inbox = "/api/v1/account/workspaces/invitations";

    [PostgresFact]
    public Task VerifiedAddressee_CanAcceptTheExactRoleOnce() => AcceptInvitationAsync(withRole: true);

    [PostgresFact]
    public Task VerifiedAddressee_CanAcceptRolelessMembershipOnce() => AcceptInvitationAsync(withRole: false);

    private async Task AcceptInvitationAsync(bool withRole)
    {
        var owner = await factory.CreateAccountAsync();
        var recipient = await factory.CreateAccountAsync();
        var stranger = await factory.CreateAccountAsync(operatorRole: true);
        var a = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View);
        var b = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var actor = await factory.JoinAsync(a.TenantId, owner.UserId);
        var email = $"{recipient.UserId:N}@example.com";
        await factory.WriteAsync(db =>
        {
            db.Set<WorkspaceMembership>().Single(m => m.Id == actor).IsOwner = true;
            var account = db.Users.Single(u => u.Id == recipient.UserId);
            account.Email = email;
            account.NormalizedEmail = email.ToUpperInvariant();
        });
        using var admin = SignedIn(owner.Token);
        using var member = SignedIn(recipient.Token);
        using var other = SignedIn(stranger.Token);
        var path = $"/api/v1/t/{a.TenantId}/invitations";
        var access = $"/api/v1/t/{a.TenantId}/authority";
        var request = new InviteWorkspaceMemberRequest(actor, email, withRole ? a.RoleId : null);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync(path, request)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync(path, request with { RoleId = b.RoleId })).StatusCode);
        using var issued = await admin.PostAsJsonAsync(path, request);
        Assert.Equal(HttpStatusCode.Created, issued.StatusCode);
        var receipt = (await issued.Content.ReadFromJsonAsync<WorkspaceInvitationIssuedResponse>())!;
        await ProblemDetailsAssert.HasCodeAsync(await admin.PostAsJsonAsync(path, request), 409, "workspace_invitation_pending");
        using var list = await admin.GetAsync(path);
        Assert.True(list.Headers.CacheControl?.NoStore);
        var pending = (await list.Content.ReadFromJsonAsync<WorkspaceInvitationsResponse>())!;
        Assert.Equal((actor, a.TenantId, receipt.Id), (pending.MembershipId, pending.TenantId, Assert.Single(pending.Items).Id));
        Assert.DoesNotContain(recipient.UserId.ToString(), await list.Content.ReadAsStringAsync());
        Assert.Empty((await other.GetFromJsonAsync<ReceivedWorkspaceInvitationResponse[]>(Inbox))!);
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync(access)).StatusCode);
        using var inbox = await member.GetAsync(Inbox);
        Assert.True(inbox.Headers.CacheControl?.NoStore);
        var invitation = Assert.Single((await inbox.Content.ReadFromJsonAsync<ReceivedWorkspaceInvitationResponse[]>())!);
        Assert.Equal((receipt.Id, a.TenantId, request.RoleId), (invitation.Id, invitation.TenantId, invitation.RoleId));

        var consent = new AcceptWorkspaceInvitationRequest(invitation.TenantId, invitation.RoleId);
        var accept = $"{Inbox}/{receipt.Id}/accept";
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsJsonAsync(accept, consent)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await member.PostAsJsonAsync(accept + "?tenantId=x", consent)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await member.PostAsJsonAsync(accept, new { consent.ExpectedWorkspaceId })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await member.PostAsJsonAsync(accept, consent with { ExpectedWorkspaceId = b.TenantId })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await member.PostAsJsonAsync(accept, consent with { ExpectedRoleId = b.RoleId })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await member.PostAsJsonAsync(accept, consent)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await member.PostAsJsonAsync(accept, consent)).StatusCode);
        var membership = (await member.GetFromJsonAsync<WorkspaceAccessResponse>(access))!;
        Assert.False(membership.IsOwner);
        Assert.Equal(withRole, membership.Permissions.Contains(AppPermissions.Roles.View));
        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync(path)).StatusCode);
        Assert.Empty((await member.GetFromJsonAsync<ReceivedWorkspaceInvitationResponse[]>(Inbox))!);
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync($"/api/v1/t/{b.TenantId}/authority")).StatusCode);
    }

    [PostgresFact]
    public async Task UnknownAddress_ProducesTheSameReceipt_AndOwnerCanWithdraw()
    {
        var owner = await factory.CreateAccountAsync();
        var a = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var actor = await factory.JoinAsync(a.TenantId, owner.UserId);
        await factory.WriteAsync(db => db.Set<WorkspaceMembership>().Single(m => m.Id == actor).IsOwner = true);
        using var client = SignedIn(owner.Token);
        var path = $"/api/v1/t/{a.TenantId}/invitations";
        using var issued = await client.PostAsJsonAsync(path, new InviteWorkspaceMemberRequest(actor, "unregistered@example.com", null));
        Assert.Equal(HttpStatusCode.Created, issued.StatusCode);
        var receipt = (await issued.Content.ReadFromJsonAsync<WorkspaceInvitationIssuedResponse>())!;
        var revoke = $"{path}/{receipt.Id}/revoke";
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsJsonAsync(revoke, new RevokeWorkspaceInvitationRequest(Guid.NewGuid()))).StatusCode);
        var review = new RevokeWorkspaceInvitationRequest(actor);
        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync(revoke, review)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(revoke, review)).StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<WorkspaceInvitationsResponse>(path))!.Items);
    }

    private HttpClient SignedIn(string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }
}
