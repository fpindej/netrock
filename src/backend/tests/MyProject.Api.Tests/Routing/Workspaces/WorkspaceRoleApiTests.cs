using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.WebApi.Features.Workspaces.Dtos.WorkspaceRoles;

namespace MyProject.Api.Tests.Routing.Workspaces;

/// <summary>Owner role administration through signed requests to the restricted database.</summary>
public sealed class WorkspaceRoleApiTests(WorkspaceAdmissionFactory factory) : IClassFixture<WorkspaceAdmissionFactory>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    [PostgresFact]
    public async Task LocalReader_CanInspectButCannotGrant_AndLosesReadAccessOnRevocation()
    {
        var user = await factory.CreateAccountAsync();
        var workspace = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View);
        var member = await factory.JoinAsync(workspace.TenantId, user.UserId, workspace.RoleId);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", user.Token);
        var path = $"/api/v1/t/{workspace.TenantId}/roles";
        var list = (await client.GetFromJsonAsync<WorkspaceRolesResponse>(path, Json))!;
        Assert.False(list.CanManage);
        Assert.Empty(list.GrantablePermissions);
        Assert.Equal(workspace.RoleId, Assert.Single(list.Roles).Id);
        using var denied = await client.PostAsJsonAsync(path, new CreateWorkspaceRoleRequest(member, "Other", []));
        await ProblemDetailsAssert.HasCodeAsync(denied, 403, "auth_insufficient_permissions");

        await factory.WriteAsync(db => db.Remove(db.Set<WorkspaceRoleAssignment>().Single(a =>
            a.TenantId == workspace.TenantId && a.MembershipId == member)));
        using var revoked = await client.GetAsync(path);
        await ProblemDetailsAssert.HasCodeAsync(revoked, 403, "auth_insufficient_permissions");
        await using var verify = factory.CreateAdminContext();
        Assert.False(verify.Set<WorkspaceAuditEvent>().Any(e => e.TenantId == workspace.TenantId));
    }

    [PostgresFact]
    public async Task OwnerEdits_StayInTheRoutedWorkspace_AndRefuseStaleForms()
    {
        var user = await factory.CreateAccountAsync(operatorRole: true);
        var a = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var b = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var membership = await factory.JoinAsync(a.TenantId, user.UserId, a.RoleId);
        var ordinary = await factory.JoinAsync(b.TenantId, user.UserId, b.RoleId);
        await factory.WriteAsync(db => db.Set<WorkspaceMembership>().Single(m => m.Id == membership).IsOwner = true);
        var path = $"/api/v1/t/{a.TenantId}/roles";
        var other = $"/api/v1/t/{b.TenantId}/roles";
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", user.Token);
        using var denied = await client.GetAsync(other);
        await ProblemDetailsAssert.HasCodeAsync(denied, 403, "auth_insufficient_permissions");
        var create = new CreateWorkspaceRoleRequest(membership, "Editors", [AppPermissions.Roles.View]);
        using var missing = await client.PostAsJsonAsync(path, new { create.Name, create.Permissions });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var wrongMembership = await client.PostAsJsonAsync(path, create with { ExpectedMembershipId = ordinary });
        await ProblemDetailsAssert.HasCodeAsync(wrongMembership, 403, "auth_insufficient_permissions");
        using var globalRole = await client.PostAsJsonAsync(path, create with { Permissions = [AppPermissions.Users.Manage] });
        await ProblemDetailsAssert.HasCodeAsync(globalRole, 400, "workspace_invalid_role");
        using var unexpected = await client.PostAsJsonAsync(path, new
        {
            expectedMembershipId = membership,
            name = "Hidden",
            permissions = Array.Empty<string>(),
            tenantId = b.TenantId
        });
        Assert.Equal(HttpStatusCode.BadRequest, unexpected.StatusCode);
        using var result = await client.PostAsJsonAsync(path, create);
        Assert.Equal(HttpStatusCode.Created, result.StatusCode);
        var id = (await result.Content.ReadFromJsonAsync<WorkspaceRoleCreatedResponse>())!.Id;
        using var duplicate = await client.PostAsJsonAsync(path, create with { Name = "editors" });
        await ProblemDetailsAssert.HasCodeAsync(duplicate, 409, "roles_role_name_taken");

        using var list = await client.GetAsync(path);
        Assert.True(list.Headers.CacheControl?.NoStore);
        var inventory = (await list.Content.ReadFromJsonAsync<WorkspaceRolesResponse>(Json))!;
        Assert.True(inventory.CanManage);
        Assert.Equal(membership, inventory.MembershipId);
        Assert.Equal(2, inventory.Roles.Count);
        Assert.Equal(1, inventory.Roles.Single(r => r.Id == a.RoleId).HolderCount);
        Assert.DoesNotContain(inventory.Roles, r => r.Id == b.RoleId);
        var expected = new ExpectedWorkspaceRole(create.Name, create.Permissions);
        var rename = new RenameWorkspaceRoleRequest(membership, expected, "Reviewers");
        using var foreign = await client.PutAsJsonAsync($"{path}/{b.RoleId}/name", rename);
        await ProblemDetailsAssert.HasCodeAsync(foreign, 404, "not_found");
        using var renamed = await client.PutAsJsonAsync($"{path}/{id}/name", rename);
        Assert.Equal(HttpStatusCode.NoContent, renamed.StatusCode);
        var grants = new SetWorkspaceGrantsRequest(membership, expected, [AppPermissions.Assistant.Use]);
        using var stale = await client.PutAsJsonAsync($"{path}/{id}/permissions", grants);
        await ProblemDetailsAssert.HasCodeAsync(stale, 409, "workspace_role_changed");
        using var saved = await client.PutAsJsonAsync($"{path}/{id}/permissions",
            grants with { Expected = expected with { Name = rename.Name } });
        Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        using var held = await DeleteAsync(a.RoleId, new ExpectedWorkspaceRole("Support", []));
        await ProblemDetailsAssert.HasCodeAsync(held, 409, "roles_role_has_users");
        using var removed = await DeleteAsync(id, new ExpectedWorkspaceRole(rename.Name, grants.Permissions));
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);

        await using var verify = factory.CreateAdminContext();
        Assert.Equal(4, verify.Set<WorkspaceAuditEvent>().Count(e => e.TenantId == a.TenantId && e.TargetId == id));
        Assert.False(verify.Set<WorkspaceAuditEvent>().Any(e => e.TenantId == b.TenantId));
        Assert.False(verify.Set<WorkspaceRole>().Any(r => r.Id == id));
        Assert.Equal("Support", verify.Set<WorkspaceRole>().Single(r => r.Id == b.RoleId).Name);

        Task<HttpResponseMessage> DeleteAsync(Guid roleId, ExpectedWorkspaceRole state) =>
            client.PostAsJsonAsync($"{path}/{roleId}/delete", new DeleteWorkspaceRoleRequest(membership, state));
    }
}
