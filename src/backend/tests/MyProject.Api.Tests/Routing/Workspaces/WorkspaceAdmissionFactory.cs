using System.Reflection;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.ApplicationParts;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Features.Admin;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Admin.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Tenancy.Directory;
using Npgsql;

namespace MyProject.Api.Tests.Routing.Workspaces;

/// <summary>
/// The real pipeline with signed access tokens and session validation, plus only the test-only
/// <see cref="WorkspaceProbeController"/>. Startup validation checks the probe like any action.
/// </summary>
/// <remarks>
/// When <see cref="PostgresFactAttribute.ConnectionString"/> is set, the app runs on a disposable
/// <see cref="PostgresRestrictedRoleDatabase"/> with forced directory row security instead of the in-memory store.
/// Requests, token issue and account seeding use the restricted runtime login. Setup verifies committed rows
/// through the administrative connection and <see cref="WriteAsync"/> uses it to simulate another writer.
/// A failed setup stops the tests.
/// </remarks>
public sealed class WorkspaceAdmissionFactory : CustomWebApplicationFactory, IAsyncLifetime
{
    private PostgresRestrictedRoleDatabase? _database;
    private NpgsqlDataSource? _runtime;

    /// <summary>
    /// A stored grant outside the workspace allowlist. In memory it is the wildcard; PostgreSQL rejects that value
    /// by check constraint, so a syntactically valid retired permission stands in.
    /// </summary>
    internal string InertStoredGrant => _database is null ? AppPermissions.Wildcard : "retired.permission";

    /// <inheritdoc />
    public async Task InitializeAsync()
    {
        if (PostgresFactAttribute.ConnectionString is null)
        {
            await WriteAsync(Install);
            return;
        }

        _database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        try
        {
            await WriteAsync(Install);
            // Several connections, and no reset on return, so a pooled session's settings can reach the next request.
            _runtime = Pool(_database);
            await AssertRestrictedRuntimeAsync(_database);
        }
        catch
        {
            await DisposeResourcesAsync();
            throw;
        }
    }

    private static NpgsqlDataSource Pool(PostgresRestrictedRoleDatabase database) =>
        database.CreateRuntimeDataSource(connection =>
        {
            connection.SearchPath = PostgresRestrictedRoleDatabase.Schema;
            connection.MaxPoolSize = 4;
            connection.NoResetOnClose = true;
        });

    // WebApplicationFactory disposes the derived host with this one. The database owns both pools.
    internal HttpClient CreateReplicaClient()
    {
        var pool = Pool(_database ?? throw new InvalidOperationException("Replicas require PostgreSQL."));
        return WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            UseRuntime(services, pool))).CreateClient();
    }

    private static void UseRuntime(IServiceCollection services, NpgsqlDataSource runtime)
    {
        services.RemoveAll<DbContextOptions<MyProjectDbContext>>();
        services.AddScoped(_ => new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(runtime, options => options.EnableRetryOnFailure()).Options);
    }

    // The relational host verifies installation before resolving any application services.
    private static void Install(MyProjectDbContext db)
    {
        var id = Guid.NewGuid();
        db.Add(new Workspace { Id = id, Name = "Default", Status = WorkspaceStatus.Pending });
        db.Add(new WorkspaceInstallation { DefaultWorkspaceId = id, Multiple = true });
    }

    /// <inheritdoc />
    Task IAsyncLifetime.DisposeAsync() => DisposeResourcesAsync();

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

            if (PostgresFactAttribute.ConnectionString is null)
            {
                return;
            }

            services.RemoveAll<IPlatformOperatorRecoveryService>();
            services.AddScoped<IPlatformOperatorRecoveryService, PlatformOperatorRecoveryService>();
            var runtime = _runtime ?? throw new InvalidOperationException("The restricted PostgreSQL runtime was not created.");
            UseRuntime(services, runtime);
        });
    }

    /// <summary>Creates an account with a live session and returns its signed access token.</summary>
    /// <param name="operatorRole">Gives the account a platform operator role. The token itself carries no authority.</param>
    public async Task<(Guid UserId, Guid SessionId, string Token)> CreateAccountAsync(bool operatorRole = false)
    {
        var id = await CreateUserAsync(operatorRole);
        var (sessionId, token) = await SignInAsync(id, proofAge: null);
        return (id, sessionId, token);
    }

    /// <summary>
    /// Creates an account whose only role is a tenant-scope role holding <paramref name="permissions"/>, with a live
    /// session, and returns its signed access token.
    /// </summary>
    internal async Task<(Guid UserId, Guid SessionId, string Token)> CreateAccountWithGrantsAsync(params string[] permissions)
    {
        var id = await CreateUserAsync(operatorRole: false);
        var roleId = Guid.NewGuid();
        var name = $"Grants-{roleId:N}";
        await WriteAsync(db =>
        {
            db.Add(new ApplicationRole { Id = roleId, Name = name, NormalizedName = name.ToUpperInvariant(), Scope = RoleScope.Tenant });
            db.AddRange(permissions.Select(permission =>
                new IdentityRoleClaim<Guid> { RoleId = roleId, ClaimType = AppPermissions.ClaimType, ClaimValue = permission }));
            db.Add(new IdentityUserRole<Guid> { UserId = id, RoleId = roleId });
        });
        var (sessionId, token) = await SignInAsync(id, proofAge: null);
        return (id, sessionId, token);
    }

    /// <summary>Creates a confirmed operator without issuing a session.</summary>
    internal Task<Guid> CreateOperatorAsync() => CreateUserAsync(operatorRole: true);

    private async Task<Guid> CreateUserAsync(bool operatorRole)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MyProjectDbContext>();
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = $"user-{Guid.NewGuid():N}",
            EmailConfirmed = true,
            LockoutEnabled = true,
            SecurityStamp = Guid.NewGuid().ToString()
        };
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

        await db.SaveChangesAsync();
        return user.Id;
    }

    /// <summary>
    /// Saves a session whose verified sign-in is <paramref name="proofAge"/> old, or that has none, and returns its
    /// signed access token.
    /// </summary>
    internal async Task<(Guid SessionId, string Token)> SignInAsync(Guid userId, TimeSpan? proofAge)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MyProjectDbContext>();
        var user = await db.Users.SingleAsync(u => u.Id == userId);
        var now = TimeProvider.System.GetUtcNow();
        var createdAt = now - (proofAge ?? TimeSpan.Zero);
        var session = new UserSession
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            CreatedAt = createdAt.UtcDateTime,
            ExpiresAt = now.AddDays(1).UtcDateTime,
            IsPersistent = false,
            VerifiedSignInAt = proofAge is null ? null : createdAt.UtcDateTime
        };
        db.Add(session);
        await db.SaveChangesAsync();
        var window = Assert.IsType<AccessTokenWindow>(
            AccessTokenWindow.TryCreate(now, TimeSpan.FromMinutes(10), session.ExpiresAt));
        var token = await scope.ServiceProvider.GetRequiredService<ITokenProvider>()
            .GenerateAccessToken(user, session.Id, window);
        return (session.Id, token);
    }

    /// <summary>Opens a separate fixture connection for PostgreSQL-only setup and assertions.</summary>
    internal MyProjectDbContext CreateAdminContext() =>
        Admin(_database ?? throw new InvalidOperationException("No PostgreSQL test database."));

    /// <summary>Creates a workspace with one role holding the given stored grants.</summary>
    internal async Task<(Guid TenantId, Guid RoleId)> CreateWorkspaceAsync(WorkspaceStatus status, params string[] grants)
    {
        var tenantId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        var ownerId = await CreateUserAsync(operatorRole: false);
        await WriteAsync(db =>
        {
            db.Add(new Workspace { Id = tenantId, Name = "Workspace", Status = status });
            db.Add(new WorkspaceMembership { TenantId = tenantId, Id = Guid.NewGuid(), UserId = ownerId, IsOwner = true });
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

    /// <summary>
    /// Changes committed state in a fresh unit of work, as another request or replica would. On PostgreSQL this
    /// uses the superuser connection, because the unscoped runtime login cannot see directory rows.
    /// </summary>
    internal async Task WriteAsync(Action<MyProjectDbContext> change)
    {
        if (_database is not null)
        {
            await using var admin = Admin(_database);
            change(admin);
            await admin.SaveChangesAsync();
            return;
        }

        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MyProjectDbContext>();
        change(db);
        await db.SaveChangesAsync();
    }

    private static MyProjectDbContext Admin(PostgresRestrictedRoleDatabase database) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(new NpgsqlConnectionStringBuilder(database.AdminConnectionString)
        { SearchPath = PostgresRestrictedRoleDatabase.Schema }.ConnectionString).Options);

    /// <summary>
    /// Proves the app's own context runs as the exact restricted login under forced directory policies: committed
    /// directory rows exist, yet an unscoped read through the app sees none of them.
    /// </summary>
    private async Task AssertRestrictedRuntimeAsync(PostgresRestrictedRoleDatabase database)
    {
        await WorkspaceDirectorySchema.AssertForcedAsync(database);
        var (tenantId, roleId) = await CreateWorkspaceAsync(WorkspaceStatus.Active, AppPermissions.Roles.View);
        var (userId, _, _) = await CreateAccountAsync();
        await JoinAsync(tenantId, userId, roleId);

        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MyProjectDbContext>();
        Assert.True(db.Database.IsNpgsql());
        var role = await db.Database.SqlQuery<RuntimeRole>($"""
            SELECT current_user::text AS "Name", r.rolsuper AS "Superuser", r.rolbypassrls AS "BypassesRowSecurity",
                   (SELECT count(*) FROM pg_auth_members m WHERE m.member = r.oid)::int AS "Memberships"
            FROM pg_roles r WHERE r.rolname = current_user
            """).SingleAsync();
        Assert.Equal(new RuntimeRole(database.RuntimeRole, false, false, 0), role);

        Assert.Equal(new[] { 0, 0, 0, 0, 0 }, await DirectoryCountsAsync(db));
        await using var admin = Admin(database);
        Assert.Equal(new[] { 2, 2, 1, 1, 1 }, await DirectoryCountsAsync(admin));
    }

    private static async Task<int[]> DirectoryCountsAsync(MyProjectDbContext db) =>
    [
        await db.Set<Workspace>().CountAsync(),
        await db.Set<WorkspaceMembership>().CountAsync(),
        await db.Set<WorkspaceRole>().CountAsync(),
        await db.Set<WorkspaceRoleAssignment>().CountAsync(),
        await db.Set<WorkspaceRolePermission>().CountAsync()
    ];

    private async Task DisposeResourcesAsync()
    {
        try
        {
            // Stop the host before the database and its runtime pool go away.
            await DisposeAsync();
        }
        finally
        {
            if (_database is not null)
            {
                await _database.DisposeAsync();
            }
        }
    }

    private sealed record RuntimeRole(string Name, bool Superuser, bool BypassesRowSecurity, int Memberships);

    private sealed class ProbeControllerProvider : IApplicationFeatureProvider<ControllerFeature>
    {
        public void PopulateFeature(IEnumerable<ApplicationPart> parts, ControllerFeature feature) =>
            feature.Controllers.Add(typeof(WorkspaceProbeController).GetTypeInfo());
    }
}
