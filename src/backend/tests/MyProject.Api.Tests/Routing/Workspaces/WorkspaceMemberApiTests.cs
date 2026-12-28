using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using MyProject.Api.Tests.Fixtures;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.WebApi.Features.Workspaces.Dtos.Members;

namespace MyProject.Api.Tests.Routing.Workspaces;

/// <summary>Two memberships of one account under different workspace owners.</summary>
public sealed class WorkspaceMemberApiTests(WorkspaceAdmissionFactory factory) : IClassFixture<WorkspaceAdmissionFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    [PostgresFact]
    public async Task OwnerChanges_AreMembershipLocal_AndCannotBeRetargeted()
    {
        var owner = await factory.CreateAccountAsync();
        var user = await factory.CreateAccountAsync(operatorRole: true);
        var a = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var b = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var actor = await factory.JoinAsync(a.TenantId, owner.UserId);
        var target = await factory.JoinAsync(a.TenantId, user.UserId);
        var elsewhere = await factory.JoinAsync(b.TenantId, user.UserId, b.RoleId);
        await factory.WriteAsync(db => db.Set<WorkspaceMembership>().Single(m => m.Id == actor).IsOwner = true);

        using var admin = factory.CreateClient();
        using var member = factory.CreateClient();
        admin.DefaultRequestHeaders.Authorization = new("Bearer", owner.Token);
        member.DefaultRequestHeaders.Authorization = new("Bearer", user.Token);
        var path = $"/api/v1/t/{a.TenantId}/members";
        var first = $"/api/v1/t/{a.TenantId}/authority";
        var second = $"/api/v1/t/{b.TenantId}/authority";
        using var list = await admin.GetAsync(path);
        Assert.True(list.Headers.CacheControl?.NoStore);
        var page = (await list.Content.ReadFromJsonAsync<WorkspaceMembersResponse>(Json))!;
        Assert.Equal((a.TenantId, actor, 3), (page.TenantId, page.MembershipId, page.TotalCount));
        Assert.True(Assert.Single(page.Items, m => m.MembershipId == target).CanManage);
        Assert.DoesNotContain(user.UserId.ToString(), await list.Content.ReadAsStringAsync());
        Assert.DoesNotContain(elsewhere.ToString(), await list.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync(path)).StatusCode);

        var empty = new ExpectedWorkspaceMember([], false);
        var assign = new SetMemberRolesRequest(actor, empty, [a.RoleId]);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PutAsJsonAsync($"{path}/{elsewhere}/roles", assign)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.PutAsJsonAsync($"{path}/{actor}/roles", assign)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await admin.PutAsJsonAsync($"{path}/{target}/roles", assign with { RoleIds = [b.RoleId] })).StatusCode);
        Assert.True(Assert.Single(page.Items, m => m.MembershipId == target).CanGrantRoles);
        await factory.WriteAsync(db => db.Users.Single(u => u.Id == user.UserId).EmailConfirmed = false);
        var pending = await admin.GetFromJsonAsync<WorkspaceMembersResponse>(path, Json);
        var row = Assert.Single(pending!.Items, m => m.MembershipId == target);
        Assert.True(row.CanManage);
        Assert.False(row.CanGrantRoles);
        Assert.Null(row.Email);
        await ProblemDetailsAssert.HasCodeAsync(await admin.PutAsJsonAsync($"{path}/{target}/roles", assign),
            400, "workspace_member_verification_required");
        await factory.WriteAsync(db => db.Users.Single(u => u.Id == user.UserId).EmailConfirmed = true);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"{path}/{target}/roles", assign)).StatusCode);
        var remove = new RemoveWorkspaceMemberRequest(actor, empty);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync($"{path}/{actor}/remove", remove)).StatusCode);
        await ProblemDetailsAssert.HasCodeAsync(await admin.PostAsJsonAsync($"{path}/{target}/remove", remove),
            409, "workspace_member_changed");

        var assigned = new ExpectedWorkspaceMember([a.RoleId], false);
        var suspension = $"{path}/{target}/suspension";
        var suspend = new SetMemberSuspensionRequest(actor, assigned, true);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync(suspension, suspend)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync(first)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await member.GetAsync(second)).StatusCode);
        var restore = new SetMemberSuspensionRequest(actor, assigned with { IsSuspended = true }, false);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync(suspension, restore)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await member.GetAsync(first)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await admin.PostAsJsonAsync($"{path}/{target}/remove", remove with { Expected = assigned })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync(first)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await member.GetAsync(second)).StatusCode);
        await using var verify = factory.CreateAdminContext();
        Assert.Equal(4, await verify.Set<WorkspaceAuditEvent>().CountAsync(e => e.TenantId == a.TenantId && e.TargetId == target));
        Assert.False(await verify.Set<WorkspaceAuditEvent>().AnyAsync(e => e.TenantId == b.TenantId));
    }
}
