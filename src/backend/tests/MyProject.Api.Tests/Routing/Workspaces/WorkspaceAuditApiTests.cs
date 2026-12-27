using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using MyProject.Api.Tests.Contracts;
using MyProject.Api.Tests.Fixtures;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.WebApi.Features.Workspaces.Dtos.Members;
using MyProject.WebApi.Features.Workspaces.Dtos.WorkspaceRoles;

namespace MyProject.Api.Tests.Routing.Workspaces;

/// <summary>The owner-only workspace audit read through signed requests to the restricted database.</summary>
public sealed class WorkspaceAuditApiTests(WorkspaceAdmissionFactory factory) : IClassFixture<WorkspaceAdmissionFactory>
{
    private static readonly DateTime Start = new(2026, 3, 1, 12, 0, 0, DateTimeKind.Utc);

    [PostgresFact]
    public async Task ListWorkspaceAuditEvents_Owner_ReadsOnlyThisWorkspaceInStablePagesAndFilters()
    {
        var a = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var b = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var owner = await OwnerAsync(a.TenantId);
        var otherOwner = await OwnerAsync(b.TenantId);
        var member = await factory.CreateAccountAsync();
        var memberId = await factory.JoinAsync(a.TenantId, member.UserId);
        var removed = Guid.NewGuid();
        var invitation = Guid.NewGuid();

        // The role receipt reuses the member's identifier as its subject: only the action decides what a target is.
        var seeded = new[]
        {
            Receipt(a.TenantId, owner.MembershipId, "workspace_member.suspended", 5, memberId),
            Receipt(a.TenantId, owner.MembershipId, "workspace_role.renamed", 4, memberId),
            Receipt(a.TenantId, memberId, "assistant.usage.first", 3),
            Receipt(a.TenantId, owner.MembershipId, "workspace_member.removed", 2, removed),
            Receipt(a.TenantId, removed, "workspace_invitation.accepted", 2, invitation),
            Receipt(a.TenantId, owner.MembershipId, "workspace.renamed", 1),
            Receipt(a.TenantId, owner.MembershipId, "workspace.future_action", 0, Guid.NewGuid()),
            Receipt(b.TenantId, otherOwner.MembershipId, "workspace_member.suspended", 9, memberId),
            Receipt(b.TenantId, removed, "workspace_member.resumed", 8, removed)
        };
        await SeedAsync(seeded);
        var expected = seeded.Where(e => e.TenantId == a.TenantId)
            .OrderByDescending(e => e.OccurredAt).ThenByDescending(e => e.Id.ToString(), StringComparer.Ordinal).ToList();

        using var client = Client(owner.Token);
        var path = Path(a.TenantId, owner.MembershipId);
        using var response = await client.GetAsync($"{path}&pageSize=100");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var body = await response.Content.ReadAsStringAsync();
        var page = (await response.Content.ReadFromJsonAsync<WorkspaceAuditContract>())!;
        Assert.Equal((a.TenantId, owner.MembershipId, 7, 1, 100), (page.TenantId, page.MembershipId, page.TotalCount,
            page.PageNumber, page.PageSize));
        Assert.Equal(expected.Select(e => (e.Action, e.OccurredAt, e.ActorMembershipId)),
            page.Items.Select(e => (e.Action, e.OccurredAt, e.ActorMembershipId)));
        Assert.Equal(ExpectedTargets(expected, memberId, removed, invitation),
            page.Items.Select(e => (e.TargetType, e.TargetId)).ToList());
        foreach (var secret in new[] { owner.UserId, member.UserId, otherOwner.UserId, b.TenantId, otherOwner.MembershipId })
        {
            Assert.DoesNotContain(secret.ToString(), body, StringComparison.OrdinalIgnoreCase);
        }
        foreach (var receipt in seeded)
        {
            // Receipt identifiers are never returned: an owner acceptance reuses a platform audit identifier.
            Assert.DoesNotContain(receipt.Id.ToString(), body, StringComparison.OrdinalIgnoreCase);
        }

        var paged = new List<WorkspaceAuditEventContract>();
        for (var number = 1; number <= 4; number++)
        {
            var part = (await client.GetFromJsonAsync<WorkspaceAuditContract>($"{path}&pageNumber={number}&pageSize=2"))!;
            Assert.Equal((7, number, 2), (part.TotalCount, part.PageNumber, part.PageSize));
            paged.AddRange(part.Items);
        }
        Assert.Equal(page.Items, paged);

        var forMember = (await client.GetFromJsonAsync<WorkspaceAuditContract>($"{path}&membershipId={memberId}"))!;
        Assert.Equal(2, forMember.TotalCount);
        Assert.Equal(["workspace_member.suspended", "assistant.usage.first"], forMember.Items.Select(e => e.Action));
        var forRemoved = (await client.GetFromJsonAsync<WorkspaceAuditContract>($"{path}&membershipId={removed}"))!;
        Assert.Equal(expected.Where(e => e.ActorMembershipId == removed || e.TargetId == removed).Select(e => e.Action),
            forRemoved.Items.Select(e => e.Action));
        var unknown = (await client.GetFromJsonAsync<WorkspaceAuditContract>($"{path}&membershipId={otherOwner.MembershipId}"))!;
        Assert.Equal((0, 0), (unknown.TotalCount, unknown.Items.Count));

        // Owner A never reads B, and B's owner sees only B.
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Path(b.TenantId, owner.MembershipId))).StatusCode);
        using var otherClient = Client(otherOwner.Token);
        var other = (await otherClient.GetFromJsonAsync<WorkspaceAuditContract>(Path(b.TenantId, otherOwner.MembershipId)))!;
        Assert.Equal(["workspace_member.suspended", "workspace_member.resumed"], other.Items.Select(e => e.Action));
        var otherForMember = (await otherClient.GetFromJsonAsync<WorkspaceAuditContract>(
            $"{Path(b.TenantId, otherOwner.MembershipId)}&membershipId={memberId}"))!;
        Assert.Equal(["workspace_member.suspended"], otherForMember.Items.Select(e => e.Action));
    }

    [PostgresFact]
    public async Task ListWorkspaceAuditEvents_ReceiptsFromRealWriters_AreTypedAndFiltered()
    {
        var workspace = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var owner = await OwnerAsync(workspace.TenantId);
        var member = await factory.CreateAccountAsync();
        var memberId = await factory.JoinAsync(workspace.TenantId, member.UserId);
        using var client = Client(owner.Token);
        var root = $"/api/v1/t/{workspace.TenantId}";

        using var created = await client.PostAsJsonAsync($"{root}/roles", new CreateWorkspaceRoleRequest(owner.MembershipId, "Editors", []));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var roleId = (await created.Content.ReadFromJsonAsync<WorkspaceRoleCreatedResponse>())!.Id;
        Assert.Equal(HttpStatusCode.NoContent, (await client.PutAsJsonAsync($"{root}/members/{memberId}/suspension",
            new SetMemberSuspensionRequest(owner.MembershipId, new ExpectedWorkspaceMember([], false), true))).StatusCode);

        using var response = await client.GetAsync(Path(workspace.TenantId, owner.MembershipId));
        using (var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync()))
        {
            Assert.Equal(["items", "membershipId", "pageNumber", "pageSize", "tenantId", "totalCount"], Names(json.RootElement));
            Assert.All(json.RootElement.GetProperty("items").EnumerateArray(), item => Assert.Equal(
                ["action", "actorMembershipId", "occurredAt", "targetId", "targetType"], Names(item)));
        }
        var page = (await response.Content.ReadFromJsonAsync<WorkspaceAuditContract>())!;
        Assert.Equal(
        [
            ("workspace_member.suspended", owner.MembershipId, "Membership", (Guid?)memberId),
            ("workspace_role.created", owner.MembershipId, "Role", roleId)
        ], page.Items.Select(e => (e.Action, e.ActorMembershipId, e.TargetType, e.TargetId)));
        var filtered = (await client.GetFromJsonAsync<WorkspaceAuditContract>(
            $"{Path(workspace.TenantId, owner.MembershipId)}&membershipId={memberId}"))!;
        Assert.Equal(["workspace_member.suspended"], filtered.Items.Select(e => e.Action));
    }

    [PostgresFact]
    public async Task ListWorkspaceAuditEvents_EmptyWorkspace_ReturnsAnEmptyPage()
    {
        var workspace = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var owner = await OwnerAsync(workspace.TenantId);
        using var client = Client(owner.Token);

        using var response = await client.GetAsync(Path(workspace.TenantId, owner.MembershipId));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = (await response.Content.ReadFromJsonAsync<WorkspaceAuditContract>())!;
        Assert.Equal((workspace.TenantId, owner.MembershipId, 0, 1, 10),
            (page.TenantId, page.MembershipId, page.TotalCount, page.PageNumber, page.PageSize));
        Assert.Empty(page.Items);
    }

    [PostgresFact]
    public async Task ListWorkspaceAuditEvents_InvalidQuery_ReturnsBadRequest()
    {
        var workspace = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var owner = await OwnerAsync(workspace.TenantId);
        await SeedAsync([Receipt(workspace.TenantId, owner.MembershipId, "workspace.renamed", 0)]);
        using var client = Client(owner.Token);
        var root = $"/api/v1/t/{workspace.TenantId}/audit";
        var path = Path(workspace.TenantId, owner.MembershipId);

        string[] invalid =
        [
            root,
            $"{root}?expectedMembershipId=",
            $"{root}?expectedMembershipId={Guid.Empty}",
            $"{root}?expectedMembershipId=not-a-guid",
            $"{path}&membershipId={Guid.Empty}",
            $"{path}&membershipId=not-a-guid",
            $"{path}&pageNumber=0",
            $"{path}&pageSize=0",
            $"{path}&pageSize=101",
            $"{path}&pageNumber=2147483647&pageSize=100"
        ];
        foreach (var url in invalid)
        {
            using var response = await client.GetAsync(url);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{url} => {response.StatusCode}");
            Assert.Contains("\"code\"", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        }

        using var anonymous = factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);
    }

    [PostgresFact]
    public async Task ListWorkspaceAuditEvents_NonOwners_AreRejected()
    {
        var workspace = await factory.CreateWorkspaceAsync(WorkspaceStatus.Active);
        var owner = await OwnerAsync(workspace.TenantId);
        await SeedAsync([Receipt(workspace.TenantId, owner.MembershipId, "workspace.renamed", 0)]);

        // An ordinary member, even naming the owner's membership, and the owner through another membership.
        var member = await factory.CreateAccountAsync();
        var memberId = await factory.JoinAsync(workspace.TenantId, member.UserId);
        using (var client = Client(member.Token))
        {
            await ProblemDetailsAssert.HasCodeAsync(await client.GetAsync(Path(workspace.TenantId, memberId)), 403,
                "auth_insufficient_permissions");
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Path(workspace.TenantId, owner.MembershipId))).StatusCode);
        }
        using (var client = Client(owner.Token))
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Path(workspace.TenantId, memberId))).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Path(workspace.TenantId, Guid.NewGuid()))).StatusCode);
        }

        // A platform operator outside the workspace, as an ordinary member, and holding a live support grant.
        var outsider = await factory.CreateAccountAsync(operatorRole: true);
        using (var client = Client(outsider.Token))
        {
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Path(workspace.TenantId, owner.MembershipId))).StatusCode);
        }
        var operatorMember = await factory.CreateAccountAsync(operatorRole: true);
        var operatorMembership = await factory.JoinAsync(workspace.TenantId, operatorMember.UserId);
        using (var client = Client(operatorMember.Token))
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Path(workspace.TenantId, operatorMembership))).StatusCode);
        }
        await EnsureMultipleAsync(workspace.TenantId);
        var supporter = await factory.CreateOperatorAsync();
        using (var client = Client((await factory.SignInAsync(supporter, TimeSpan.FromMinutes(1))).Token))
        {
            using var started = await client.PostAsync($"/api/v1/admin/workspaces/{workspace.TenantId:D}/support",
                new StringContent("""{"reason":"SupportRequest"}""", Encoding.UTF8, "application/json"));
            Assert.Equal(HttpStatusCode.Created, started.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Path(workspace.TenantId, owner.MembershipId))).StatusCode);
        }

        // Owners that lost their standing: demoted, suspended, replaced (demoted and suspended) and removed.
        var demoted = await OwnerAsync(workspace.TenantId);
        var suspended = await OwnerAsync(workspace.TenantId);
        var replaced = await OwnerAsync(workspace.TenantId);
        var removed = await OwnerAsync(workspace.TenantId);
        foreach (var former in new[] { demoted, suspended, replaced, removed })
        {
            using var client = Client(former.Token);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync(Path(workspace.TenantId, former.MembershipId))).StatusCode);
        }
        await factory.WriteAsync(db =>
        {
            db.Set<WorkspaceMembership>().Single(m => m.Id == demoted.MembershipId).IsOwner = false;
            db.Set<WorkspaceMembership>().Single(m => m.Id == suspended.MembershipId).IsSuspended = true;
            var replacedMembership = db.Set<WorkspaceMembership>().Single(m => m.Id == replaced.MembershipId);
            replacedMembership.IsOwner = false;
            replacedMembership.IsSuspended = true;
            db.Remove(db.Set<WorkspaceMembership>().Single(m => m.Id == removed.MembershipId));
        });
        using (var client = Client(demoted.Token))
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Path(workspace.TenantId, demoted.MembershipId))).StatusCode);
        }
        foreach (var former in new[] { suspended, replaced, removed })
        {
            using var client = Client(former.Token);
            Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(Path(workspace.TenantId, former.MembershipId))).StatusCode);
        }

        // The remaining owner still reads, and nothing above wrote a receipt.
        using (var client = Client(owner.Token))
        {
            var page = (await client.GetFromJsonAsync<WorkspaceAuditContract>(Path(workspace.TenantId, owner.MembershipId)))!;
            Assert.Equal(["workspace.renamed"], page.Items.Select(e => e.Action));
        }
    }

    private static string[] Names(JsonElement element) =>
        element.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray();

    private static List<(string?, Guid?)> ExpectedTargets(IEnumerable<WorkspaceAuditEvent> expected, Guid memberId,
        Guid removed, Guid invitation) => expected.Select(e => e.Action switch
        {
            "workspace_member.suspended" => ("Membership", (Guid?)memberId),
            "workspace_role.renamed" => ("Role", memberId),
            "workspace_member.removed" => ("Membership", removed),
            "workspace_invitation.accepted" => ("Invitation", invitation),
            _ => ((string?)null, (Guid?)null)
        }).ToList();

    private async Task<(Guid UserId, Guid MembershipId, string Token)> OwnerAsync(Guid tenantId)
    {
        var account = await factory.CreateAccountAsync();
        var membershipId = await factory.JoinAsync(tenantId, account.UserId);
        await factory.WriteAsync(db => db.Set<WorkspaceMembership>().Single(m => m.Id == membershipId).IsOwner = true);
        return (account.UserId, membershipId, account.Token);
    }

    private static WorkspaceAuditEvent Receipt(Guid tenantId, Guid actor, string action, int seconds, Guid? target = null) =>
        new()
        {
            TenantId = tenantId,
            Id = Guid.NewGuid(),
            ActorMembershipId = actor,
            Action = action,
            TargetId = target,
            OccurredAt = Start.AddSeconds(seconds).AddTicks(10 * seconds + 10)
        };

    private async Task SeedAsync(IEnumerable<WorkspaceAuditEvent> receipts)
    {
        await using var admin = factory.CreateAdminContext();
        admin.AddRange(receipts);
        await admin.SaveChangesAsync();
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

    private HttpClient Client(string token)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }

    private static string Path(Guid tenantId, Guid expectedMembershipId) =>
        $"/api/v1/t/{tenantId}/audit?expectedMembershipId={expectedMembershipId}";
}
