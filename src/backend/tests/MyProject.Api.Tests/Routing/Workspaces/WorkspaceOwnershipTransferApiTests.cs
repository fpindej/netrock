using System.Net;
using System.Net.Http.Json;
using MyProject.Api.Tests.Fixtures;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.WebApi.Features.Workspaces.Dtos;

namespace MyProject.Api.Tests.Routing.Workspaces;

/// <summary>Owner consent and exact membership checks through separate signed-in sessions.</summary>
public sealed class WorkspaceOwnershipTransferApiTests(WorkspaceAdmissionFactory factory) : IClassFixture<WorkspaceAdmissionFactory>
{
    [PostgresFact]
    public async Task OnlyTheOfferingOwnerCanWithdraw_OnlyTheRecipientCanAccept()
    {
        var owner = await factory.CreateAccountAsync();
        var coOwner = await factory.CreateAccountAsync();
        var recipient = await factory.CreateAccountAsync();
        var a = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var b = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var actor = await factory.JoinAsync(a.TenantId, owner.UserId);
        var peerId = await factory.JoinAsync(a.TenantId, coOwner.UserId);
        var target = await factory.JoinAsync(a.TenantId, recipient.UserId);
        var foreign = await factory.JoinAsync(b.TenantId, recipient.UserId);
        await factory.WriteAsync(db =>
        {
            foreach (var m in db.Set<WorkspaceMembership>().Where(m => m.Id == actor || m.Id == peerId))
            {
                m.IsOwner = true;
            }
        });

        using var stale = SignedIn(owner.Token);
        using var admin = SignedIn((await factory.SignInAsync(owner.UserId, TimeSpan.FromMinutes(1))).Token);
        using var member = SignedIn(recipient.Token);
        using var peer = SignedIn(coOwner.Token);
        var path = $"/api/v1/t/{a.TenantId}/ownership-transfers";
        const string inbox = "/api/v1/account/workspaces/owner-offers";
        var request = new OfferOwnershipTransferRequest(actor, target, null);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/v1/t/{b.TenantId}/ownership-transfers")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(path, new { request.ExpectedMembershipId, request.RecipientMembershipId })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(path, request with { RecipientMembershipId = foreign })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await peer.PostAsJsonAsync(path, request)).StatusCode);

        await ProblemDetailsAssert.HasCodeAsync(await stale.PostAsJsonAsync(path, request), 403, "workspace_sign_in_required");
        using var issued = await admin.PostAsJsonAsync(path, request);
        Assert.Equal(HttpStatusCode.Created, issued.StatusCode);
        var receipt = (await issued.Content.ReadFromJsonAsync<OwnershipTransferReceiptResponse>())!;
        using var review = await admin.GetAsync(path);
        Assert.True(review.Headers.CacheControl?.NoStore);
        var view = (await review.Content.ReadFromJsonAsync<OwnershipTransferResponse>())!;
        Assert.Equal((a.TenantId, actor, receipt.Id, target), (view.TenantId, view.MembershipId, view.Transfer!.Id, view.Transfer.RecipientMembershipId));
        Assert.True(view.Transfer.CanWithdraw && view.Transfer.CanReplace);
        Assert.DoesNotContain(recipient.UserId.ToString(), await review.Content.ReadAsStringAsync());
        var otherView = (await peer.GetFromJsonAsync<OwnershipTransferResponse>(path))!;
        Assert.False(otherView.Transfer!.CanWithdraw);
        Assert.False(otherView.Transfer.CanReplace);
        var withdraw = $"{path}/{receipt.Id}/withdraw";
        Assert.Equal(HttpStatusCode.Conflict, (await peer.PostAsJsonAsync(withdraw, new WithdrawOwnershipTransferRequest(peerId))).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(path, request)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync(withdraw, new WithdrawOwnershipTransferRequest(actor))).StatusCode);
        Assert.Null((await admin.GetFromJsonAsync<OwnershipTransferResponse>(path))!.Transfer);
        Assert.Equal(HttpStatusCode.NotFound, (await member.PostAsync($"{inbox}/{receipt.Id}/accept", null)).StatusCode);

        Assert.Equal(HttpStatusCode.Created, (await admin.PostAsJsonAsync(path, request)).StatusCode);
        var addressed = Assert.Single((await member.GetFromJsonAsync<OwnershipOfferResponse[]>(inbox))!);
        Assert.True(addressed.IsTransfer);
        Assert.False(addressed.IsRecovery);
        var accept = $"{inbox}/{addressed.Id}/accept";
        Assert.Equal(HttpStatusCode.NotFound, (await peer.PostAsync(accept, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await member.PostAsync(accept, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await member.PostAsync(accept, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await member.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await peer.GetAsync(path)).StatusCode);
    }

    private HttpClient SignedIn(string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }
}
