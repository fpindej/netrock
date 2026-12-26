using System.Reflection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;

namespace MyProject.Api.Tests.Routing.Workspaces;

/// <summary>
/// The real pipeline with signed access tokens and session validation, plus only the test-only
/// <see cref="WorkspaceProbeController"/>. Startup validation checks the probe like any action.
/// </summary>
public sealed class WorkspaceAdmissionFactory : CustomWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        // As in Development: a scoped workspace handler captured by a singleton would fail here.
        builder.UseDefaultServiceProvider(options => options.ValidateScopes = true);
        builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<AuthenticationOptions>(options =>
            {
                options.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            });
            services.AddControllers().ConfigureApplicationPartManager(manager =>
                manager.FeatureProviders.Add(new ProbeControllerProvider()));
        });
    }

    /// <summary>Creates an account with a live session and returns its signed access token.</summary>
    /// <param name="operatorRole">Gives the account a platform operator role, whose token carries the wildcard.</param>
    public async Task<(Guid UserId, Guid SessionId, string Token)> CreateAccountAsync(bool operatorRole = false)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MyProjectDbContext>();
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = $"user-{Guid.NewGuid():N}", SecurityStamp = "stamp" };
        db.Add(user);
        if (operatorRole)
        {
            var role = new ApplicationRole
            {
                Id = Guid.NewGuid(),
                Name = $"Operator-{Guid.NewGuid():N}",
                Scope = RoleScope.Platform,
                GrantsAllPermissions = true
            };
            db.AddRange(role, new IdentityUserRole<Guid> { UserId = user.Id, RoleId = role.Id });
        }

        var now = TimeProvider.System.GetUtcNow();
        var session = new UserSession
        {
            Id = Guid.NewGuid(),
            UserId = user.Id,
            CreatedAt = now.UtcDateTime,
            ExpiresAt = now.AddDays(1).UtcDateTime,
            IsPersistent = false
        };
        db.Add(session);
        await db.SaveChangesAsync();
        var window = Assert.IsType<AccessTokenWindow>(AccessTokenWindow.TryCreate(now, TimeSpan.FromMinutes(10), session.ExpiresAt));
        var token = await scope.ServiceProvider.GetRequiredService<ITokenProvider>().GenerateAccessToken(user, session.Id, window);
        return (user.Id, session.Id, token);
    }

    /// <summary>Creates a workspace with one role holding the given stored grants.</summary>
    internal async Task<(Guid TenantId, Guid RoleId)> CreateWorkspaceAsync(WorkspaceStatus status, params string[] grants)
    {
        var tenantId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        await WriteAsync(db =>
        {
            db.Add(new Workspace { Id = tenantId, Name = "Workspace", Status = status });
            // Every workspace uses the same role name, as the isolation matrix requires.
            db.Add(new WorkspaceRole { TenantId = tenantId, Id = roleId, Name = "Support", NormalizedName = "SUPPORT", Rank = 10 });
            db.AddRange(grants.Select(p => new WorkspaceRolePermission { TenantId = tenantId, RoleId = roleId, Permission = p }));
        });
        return (tenantId, roleId);
    }

    /// <summary>Adds a membership, optionally holding the given role.</summary>
    public async Task<Guid> JoinAsync(Guid tenantId, Guid userId, Guid? roleId = null)
    {
        var membershipId = Guid.NewGuid();
        await WriteAsync(db =>
        {
            db.Add(new WorkspaceMembership { TenantId = tenantId, Id = membershipId, UserId = userId });
            if (roleId is { } role)
            {
                db.Add(new WorkspaceRoleAssignment { TenantId = tenantId, MembershipId = membershipId, RoleId = role });
            }
        });
        return membershipId;
    }

    /// <summary>Changes committed state in a fresh unit of work, as another request or replica would.</summary>
    internal async Task WriteAsync(Action<MyProjectDbContext> change)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MyProjectDbContext>();
        change(db);
        await db.SaveChangesAsync();
    }

    private sealed class ProbeControllerProvider : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature) =>
            feature.Controllers.Add(typeof(WorkspaceProbeController).GetTypeInfo());
    }
}
