using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using MyProject.Api.Tests.Fixtures;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.WebApi.Features.Admin.Dtos.Workspaces;

namespace MyProject.Api.Tests.Routing.Workspaces;

/// <summary>Operator provisioning and recipient consent through separate signed-in accounts.</summary>
public sealed class WorkspaceProvisioningApiTests(WorkspaceAdmissionFactory factory) : IClassFixture<WorkspaceAdmissionFactory>
{
    private const string Path = "/api/v1/admin/workspaces";

    [PostgresFact]
    public async Task Provisioning_RequiresExplicitModeLiveAuthorityAndRecipientConsent()
    {
        var actor = await factory.CreateOperatorAsync();
        var nominee = await factory.CreateAccountAsync();
        var first = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var fresh = await factory.SignInAsync(actor, TimeSpan.FromMinutes(1));
        var stale = await factory.SignInAsync(actor, TimeSpan.FromMinutes(16));
        using var member = factory.CreateClient();
        using var admin = factory.CreateClient();
        member.DefaultRequestHeaders.Authorization = new("Bearer", nominee.Token);
        var input = new CreateWorkspaceRequest("Another workspace", nominee.UserId);
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync(Path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync(Path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.PostAsJsonAsync(Path, input)).StatusCode);
        admin.DefaultRequestHeaders.Authorization = new("Bearer", fresh.Token);
        await using var verify = factory.CreateAdminContext();
        await verify.Set<WorkspaceInstallation>().ExecuteDeleteAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(Path)).StatusCode);
        var before = await verify.Set<Workspace>().CountAsync();
        verify.Add(new WorkspaceInstallation { DefaultWorkspaceId = first.TenantId, Multiple = false });
        await verify.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsJsonAsync(Path, input)).StatusCode);
        await verify.Set<WorkspaceInstallation>().ExecuteUpdateAsync(s => s.SetProperty(x => x.Multiple, true));
        admin.DefaultRequestHeaders.Authorization = new("Bearer", stale.Token);
        await ProblemDetailsAssert.HasCodeAsync(await admin.PostAsJsonAsync(Path, input), 403, "workspace_sign_in_required");
        admin.DefaultRequestHeaders.Authorization = new("Bearer", fresh.Token);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(Path + "?tenantId=x", input)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(Path, input with { Name = " x" })).StatusCode);
        Assert.Empty(await verify.Set<WorkspaceOwnerOffer>().ToListAsync());
        Assert.Equal(before, await verify.Set<Workspace>().CountAsync());

        var created = await admin.PostAsJsonAsync(Path, input);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var receipt = (await created.Content.ReadFromJsonAsync<OwnerOfferReceiptResponse>())!;
        var listing = await admin.GetAsync(Path);
        Assert.True(listing.Headers.CacheControl?.NoStore);
        var text = await listing.Content.ReadAsStringAsync();
        Assert.DoesNotContain(nominee.UserId.ToString(), text);
        var page = (await listing.Content.ReadFromJsonAsync<WorkspaceCatalogResponse>())!;
        Assert.True(page.Multiple);
        Assert.Equal(before + 1, page.TotalCount);
        var pending = Assert.Single(page.Items, i => i.Id == receipt.Id);
        Assert.Equal("Pending", pending.Status);
        Assert.Equal(receipt.OfferId, pending.OfferId);
        var authority = $"/api/v1/t/{receipt.Id}/authority";
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(authority)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync(authority)).StatusCode);

        var offers = $"{Path}/{receipt.Id}/owner-offers";
        var cancel = new CancelOwnerOfferRequest(receipt.OfferId);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync(offers + "/cancel", cancel)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(offers, new { input.NomineeUserId })).StatusCode);
        var issued = await admin.PostAsJsonAsync(offers, new IssueOwnerOfferRequest(nominee.UserId, null));
        Assert.Equal(HttpStatusCode.Created, issued.StatusCode);
        var replacement = (await issued.Content.ReadFromJsonAsync<OwnerOfferReceiptResponse>())!;
        await ProblemDetailsAssert.HasCodeAsync(await admin.PostAsJsonAsync(offers + "/cancel", cancel), 409, "workspace_offer_changed");
        var accept = $"/api/v1/account/workspaces/owner-offers/{replacement.OfferId}/accept";
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync(accept, null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await member.PostAsync(accept, null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await member.GetAsync(authority)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(authority)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync(Path)).StatusCode);
    }
}
