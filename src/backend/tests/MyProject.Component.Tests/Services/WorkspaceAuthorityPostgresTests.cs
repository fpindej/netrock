using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Tenancy;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Component.Tests.Services;

/// <summary>Authority on a shared account with deliberately overlapping membership and role IDs.</summary>
public sealed class WorkspaceAuthorityPostgresTests
{
    private readonly Guid _user = Guid.NewGuid();
    private readonly Guid _secondOwner = Guid.NewGuid();
    private readonly Guid _member = Guid.NewGuid();
    private readonly Guid _role = Guid.NewGuid();
    private readonly Guid _a = Guid.NewGuid();
    private readonly Guid _b = Guid.NewGuid();

    [PostgresFact]
    public async Task MissingInstallation_DeniesMembershipEvenWithAnActiveOwner()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await SeedAsync(database);
        await using var db = database.CreateContext();
        var scope = TenantScope.ForTenant(_a);
        Assert.NotNull(await db.ReadWorkspaceAuthorityAsync(_user, scope));
        await db.Set<WorkspaceInstallation>().ExecuteDeleteAsync();
        Assert.Null(await db.ReadWorkspaceAuthorityAsync(_user, scope));
    }

    [PostgresFact]
    public async Task AssistantCapabilities_NeverCrossMembershipsOrGrantToolAccess()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await SeedAsync(database);
        await using var writer = database.CreateContext();
        await using var reader = database.CreateContext();
        string[] local =
        [
            AppPermissions.Assistant.History, AppPermissions.Assistant.PersonalKeys, AppPermissions.Assistant.WorkspaceKeys,
            AppPermissions.Assistant.Premium, AppPermissions.Assistant.Restricted
        ];
        foreach (var permission in local.Append(AppPermissions.Assistant.Tools).Append(AppPermissions.Assistant.Actions))
        {
            writer.Add(new WorkspaceRolePermission { TenantId = _b, RoleId = _role, Permission = permission });
        }
        await writer.SaveChangesAsync();

        var a = await reader.ReadWorkspaceAuthorityAsync(_user, TenantScope.ForTenant(_a));
        var b = await reader.ReadWorkspaceAuthorityAsync(_user, TenantScope.ForTenant(_b));
        Assert.NotNull(a);
        Assert.NotNull(b);
        Assert.True(Grants(a).SetEquals(RolePermissionPolicy.WorkspaceGrants));
        Assert.True(Grants(b).SetEquals(local.Append(AppPermissions.Assistant.Use)));
        await writer.Set<WorkspaceRolePermission>().Where(p => p.TenantId == _b && p.Permission == AppPermissions.Assistant.Premium)
            .ExecuteDeleteAsync();
        var changed = await reader.ReadWorkspaceAuthorityAsync(_user, TenantScope.ForTenant(_b));
        Assert.NotNull(changed);
        Assert.DoesNotContain(AppPermissions.Assistant.Premium, Grants(changed));
    }

    [PostgresFact]
    public async Task WorkspaceGrants_UseBothKeysAndIgnoreGlobalAuthority()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await SeedAsync(database);
        var counter = new CommandCounter();
        await using var db = database.CreateContext(counter);
        var a = await db.ReadWorkspaceAuthorityAsync(_user, TenantScope.ForTenant(_a));
        var b = await db.ReadWorkspaceAuthorityAsync(_user, TenantScope.ForTenant(_b));

        Assert.NotNull(a);
        Assert.Equal(_a, a.TenantId);
        Assert.Equal(_user, a.UserId);
        Assert.Equal(_member, a.MembershipId);
        Assert.True(a.IsOwner);
        Assert.Equal(45, a.Rank);
        Assert.Equal(_role, Assert.Single(a.RoleIds));
        Assert.True(Grants(a).SetEquals(RolePermissionPolicy.WorkspaceGrants));
        Assert.False(a.HasPermission(_b, _user, _member, AppPermissions.Roles.View));
        Assert.False(a.HasPermission(_a, Guid.NewGuid(), _member, AppPermissions.Roles.View));
        Assert.False(a.HasPermission(_a, _user, Guid.NewGuid(), AppPermissions.Roles.View));
        Assert.False(a.HasPermission(_a, _user, _member, "removed.permission"));
        Assert.False(a.HasPermission(_a, _user, _member, AppPermissions.Wildcard));
        Assert.NotNull(b);
        Assert.Equal(_b, b.TenantId);
        Assert.False(b.IsOwner);
        Assert.Equal(3, b.Rank);
        Assert.Equal(AppPermissions.Assistant.Use, Assert.Single(Grants(b)));
        Assert.Equal(4, counter.Count); // One binding and one grant query per workspace.
        Assert.Empty(db.ChangeTracker.Entries());
    }

    [PostgresFact]
    public async Task OnlyConfirmedAcceptedActiveOwners_CanKeepAWorkspaceOpen()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await SeedAsync(database);
        await using var reader = database.CreateContext();
        await using var writer = database.CreateContext();
        var scope = TenantScope.ForTenant(_b);
        var account = writer.Users.Where(u => u.Id == _secondOwner);
        var owner = writer.Set<WorkspaceMembership>().Where(m => m.TenantId == _b && m.IsOwner);

        await account.ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailConfirmed, false));
        Assert.Null(await reader.ReadWorkspaceAuthorityAsync(_user, scope));
        await account.ExecuteUpdateAsync(s => s.SetProperty(u => u.EmailConfirmed, true)
            .SetProperty(u => u.InvitedAt, DateTime.UnixEpoch));
        Assert.Null(await reader.ReadWorkspaceAuthorityAsync(_user, scope));
        await account.ExecuteUpdateAsync(s => s.SetProperty(u => u.InvitedAt, (DateTime?)null));
        Assert.NotNull(await reader.ReadWorkspaceAuthorityAsync(_user, scope));
        await owner.ExecuteUpdateAsync(s => s.SetProperty(m => m.IsSuspended, true));
        Assert.Null(await reader.ReadWorkspaceAuthorityAsync(_user, scope));
        Assert.NotNull(await reader.ReadWorkspaceAuthorityAsync(_user, TenantScope.ForTenant(_a)));
    }

    [PostgresFact]
    public async Task RepeatedReads_UnionOnlyCurrentRoleGrantsAndRanks()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await SeedAsync(database);
        var extra = Guid.NewGuid();
        var other = Guid.NewGuid();
        await using var writer = database.CreateContext();
        await writer.Set<WorkspaceMembership>().Where(m => m.TenantId == _a && m.Id == _member)
            .ExecuteUpdateAsync(setters => setters.SetProperty(m => m.IsOwner, false));
        writer.AddRange(
            new ApplicationUser { Id = other, UserName = "other", SecurityStamp = "test", EmailConfirmed = true },
            new WorkspaceMembership { TenantId = _a, Id = other, UserId = other, IsOwner = true },
            new WorkspaceRole { TenantId = _a, Id = extra, Name = "Lead", NormalizedName = "LEAD", Rank = 60 },
            new WorkspaceRoleAssignment { TenantId = _a, MembershipId = other, RoleId = extra },
            new WorkspaceRolePermission { TenantId = _a, RoleId = extra, Permission = AppPermissions.Roles.View },
            new WorkspaceRolePermission { TenantId = _a, RoleId = extra, Permission = AppPermissions.Assistant.Use });
        await writer.SaveChangesAsync();

        var counter = new CommandCounter();
        await using var db = database.CreateContext(counter);
        var scope = TenantScope.ForTenant(_a);
        var initial = await db.ReadWorkspaceAuthorityAsync(_user, scope);
        Assert.NotNull(initial);
        Assert.DoesNotContain(AppPermissions.Assistant.Use, Grants(initial));
        writer.Add(new WorkspaceRoleAssignment { TenantId = _a, MembershipId = _member, RoleId = extra });
        await writer.SaveChangesAsync();

        var promoted = await db.ReadWorkspaceAuthorityAsync(_user, scope);
        Assert.NotNull(promoted);
        Assert.Equal(60, promoted.Rank);
        Assert.True(promoted.RoleIds.SetEquals([_role, extra]));
        Assert.True(Grants(promoted).SetEquals([AppPermissions.Roles.View, AppPermissions.Assistant.Use]));
        await writer.Set<WorkspaceRoleAssignment>()
            .Where(a => a.TenantId == _a && a.RoleId == extra && a.MembershipId == _member)
            .ExecuteDeleteAsync();

        var demoted = await db.ReadWorkspaceAuthorityAsync(_user, scope);
        Assert.NotNull(demoted);
        Assert.Equal(45, demoted.Rank);
        Assert.Equal(AppPermissions.Roles.View, Assert.Single(Grants(demoted)));
        Assert.Equal(6, counter.Count); // No per-role round trips.
    }

    [PostgresFact]
    public async Task AccountWithoutMembership_CannotUseGlobalWildcardOrImplicitSelection()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await SeedAsync(database);
        var counter = new CommandCounter();
        await using var db = database.CreateContext(counter);
        Assert.Null(await db.ReadWorkspaceAuthorityAsync(_user, default));
        Assert.Null(await db.ReadWorkspaceAuthorityAsync(_user, TenantScope.System));
        Assert.Null(await db.ReadWorkspaceAuthorityAsync(_user, TenantScope.Account));
        Assert.Null(await db.ReadWorkspaceAuthorityAsync(_user, TenantScope.Platform));
        Assert.Null(await db.ReadWorkspaceAuthorityAsync(Guid.Empty, TenantScope.ForTenant(_a)));
        Assert.Equal(0, counter.Count);

        await using var writer = database.CreateContext();
        await writer.Set<WorkspaceMembership>().Where(m => m.TenantId == _a).ExecuteDeleteAsync();
        Assert.Null(await db.ReadWorkspaceAuthorityAsync(_user, TenantScope.ForTenant(_a)));
        Assert.Null(await db.ReadWorkspaceAuthorityAsync(Guid.NewGuid(), TenantScope.ForTenant(_b)));
        Assert.Null(await db.ReadWorkspaceAuthorityAsync(_user, TenantScope.ForTenant(Guid.NewGuid())));
        Assert.NotNull(await db.ReadWorkspaceAuthorityAsync(_user, TenantScope.ForTenant(_b)));
    }

    [PostgresFact]
    public async Task RereadAfterSuspensionRemovalAndRejoin_NeverRecoversOldGrants()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await SeedAsync(database);
        await using var db = database.CreateContext();
        await using var writer = database.CreateContext();
        var scope = TenantScope.ForTenant(_a);
        Assert.NotNull(await db.ReadWorkspaceAuthorityAsync(_user, scope));

        var workspace = writer.Set<Workspace>().Where(w => w.Id == _a);
        foreach (var state in new[] { WorkspaceStatus.Pending, WorkspaceStatus.Suspended })
        {
            await workspace.ExecuteUpdateAsync(s => s.SetProperty(w => w.Status, state));
            Assert.Null(await db.ReadWorkspaceAuthorityAsync(_user, scope));
        }

        await workspace.ExecuteUpdateAsync(s => s.SetProperty(w => w.Status, WorkspaceStatus.Active));
        var memberships = writer.Set<WorkspaceMembership>().Where(m => m.TenantId == _a);
        await memberships.ExecuteUpdateAsync(s => s.SetProperty(m => m.IsSuspended, true));
        Assert.Null(await db.ReadWorkspaceAuthorityAsync(_user, scope));
        await memberships.ExecuteDeleteAsync();
        Assert.Null(await db.ReadWorkspaceAuthorityAsync(_user, scope));

        var replacement = Guid.NewGuid();
        writer.Add(new WorkspaceMembership { TenantId = _a, Id = replacement, UserId = _user });
        await writer.SaveChangesAsync();
        Assert.Null(await db.ReadWorkspaceAuthorityAsync(_user, scope)); // Still ownerless.
        writer.Add(new WorkspaceMembership { TenantId = _a, Id = Guid.NewGuid(), UserId = _secondOwner, IsOwner = true });
        await writer.SaveChangesAsync();
        var rejoined = await db.ReadWorkspaceAuthorityAsync(_user, scope);
        Assert.NotNull(rejoined);
        Assert.Equal(replacement, rejoined.MembershipId);
        Assert.False(rejoined.IsOwner);
        Assert.Empty(Grants(rejoined));
        Assert.Empty(rejoined.RoleIds);
        Assert.Equal(0, rejoined.Rank);
    }

    private static HashSet<string> Grants(WorkspaceAuthority authority) =>
        AppPermissions.All.Where(p => authority.HasPermission(authority.TenantId, authority.UserId, authority.MembershipId, p))
            .ToHashSet(StringComparer.Ordinal);

    private async Task SeedAsync(IdentityPostgresDatabase database)
    {
        await using var db = database.CreateContext();
        var global = TestRoles.Create(AppRoles.Superuser);
        db.AddRange(new ApplicationUser { Id = _user, UserName = "member", EmailConfirmed = true, SecurityStamp = "test" },
            new ApplicationUser { Id = _secondOwner, UserName = "owner", EmailConfirmed = true },
            new WorkspaceMembership { TenantId = _b, Id = Guid.NewGuid(), UserId = _secondOwner, IsOwner = true },
            global, new IdentityUserRole<Guid> { UserId = _user, RoleId = global.Id });

        db.Add(new WorkspaceInstallation { DefaultWorkspaceId = _a, Multiple = true });
        foreach (var id in new[] { _a, _b })
        {
            db.AddRange(
                new Workspace { Id = id, Name = "Example", Status = WorkspaceStatus.Active },
                new WorkspaceMembership { TenantId = id, Id = _member, UserId = _user, IsOwner = id == _a },
                new WorkspaceRole { TenantId = id, Id = _role, Name = "Support", NormalizedName = "SUPPORT", Rank = id == _a ? 45 : 3 },
                new WorkspaceRoleAssignment { TenantId = id, MembershipId = _member, RoleId = _role });
            foreach (var permission in new[]
                     {
                         id == _a ? AppPermissions.Roles.View : AppPermissions.Assistant.Use,
                         AppPermissions.Jobs.Manage, AppPermissions.Users.Manage,
                         AppPermissions.Users.ManageTwoFactor, AppPermissions.Users.View, AppPermissions.Users.ViewPii,
                         AppPermissions.Users.AssignRoles, "removed.permission"
                     })
            {
                db.Add(new WorkspaceRolePermission { TenantId = id, RoleId = _role, Permission = permission });
            }
        }

        await db.SaveChangesAsync();
    }
}
