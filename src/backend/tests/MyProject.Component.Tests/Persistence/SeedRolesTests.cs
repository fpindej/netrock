using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Caching.Constants;
using MyProject.Application.Features.Audit;
using MyProject.Application.Identity.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Persistence.Extensions;
using Serilog;
using Serilog.Events;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// Startup role seeding against a real <see cref="RoleManager{TRole}"/> and role store over the
/// InMemory provider or PostgreSQL. Every seeder write uses tracked entity changes, so the convergence, the
/// abort and the revocation paths run here end to end (InMemory ignores transactions and
/// runs each execution strategy delegate once). Each seeding run uses a fresh context, like a
/// new startup scope, and assertions read the persisted state through another fresh context.
/// </summary>
public class SeedRolesTests : IDisposable
{
    private const string OriginalStamp = "original-stamp";

    private static readonly string[] AdminDefaults =
        AppRoles.Definitions.Single(d => d.Name == AppRoles.Admin).DefaultPermissions.ToArray();

    private readonly InMemoryDatabaseRoot _databaseRoot = new();
    private readonly string _databaseName = Guid.NewGuid().ToString();
    private readonly List<MyProjectDbContext> _contexts = [];
    private readonly HybridCache _hybridCache = Substitute.For<HybridCache>();
    private readonly FakeTimeProvider _timeProvider = new(new DateTimeOffset(2026, 3, 1, 8, 0, 0, TimeSpan.Zero));
    private readonly CollectingSink _sink = new();
    private readonly ILogger _logger;

    public SeedRolesTests()
    {
        _logger = new LoggerConfiguration().MinimumLevel.Verbose().WriteTo.Sink(_sink).CreateLogger();
    }

    public void Dispose()
    {
        foreach (var context in _contexts)
        {
            context.Dispose();
        }
    }

    #region Creation and convergence

    [Fact]
    public async Task EmptyDatabase_CreatesBuiltInRolesWithTheirScope()
    {
        await SeedRolesAsync();

        var roles = Read(c => c.Roles.AsNoTracking().ToDictionary(r => r.Name!));
        Assert.Equal(RoleScope.Platform, roles[AppRoles.Superuser].Scope);
        Assert.True(roles[AppRoles.Superuser].GrantsAllPermissions);
        Assert.Equal(RoleScope.Tenant, roles[AppRoles.Admin].Scope);
        Assert.False(roles[AppRoles.Admin].GrantsAllPermissions);
        Assert.Equal(RoleScope.Tenant, roles[AppRoles.User].Scope);
        Assert.Equal(AdminDefaults.Order(StringComparer.Ordinal), PermissionsOf(roles[AppRoles.Admin].Id));
        Assert.Empty(Read(c => c.AuditEvents.ToList()));
        await AssertNoCacheEvictions();
    }

    [Fact]
    public async Task ConvergedDatabase_WritesNothing()
    {
        await SeedRolesAsync();
        var superuserId = Read(c => c.Roles.Single(r => r.Name == AppRoles.Superuser).Id);
        var holderId = Arrange(c => AddUser(c, "holder@example.com", superuserId));
        var roleStampsBefore = Read(c => c.Roles.AsNoTracking().ToDictionary(r => r.Id, r => r.ConcurrencyStamp));
        _hybridCache.ClearReceivedCalls();

        await SeedRolesAsync();

        Assert.Equal(roleStampsBefore,
            Read(c => c.Roles.AsNoTracking().ToDictionary(r => r.Id, r => r.ConcurrencyStamp)));
        AssertNotRotated(holderId);
        await AssertNoCacheEvictions();
        Assert.Empty(Read(c => c.AuditEvents.ToList()));
    }

    [Fact]
    public async Task PreScopeSuperuserRow_BecomesPlatformOperatorAndRotatesHolders()
    {
        // The added-column migration gives every existing row 'Tenant', the grants-all Superuser
        // row included; the first boot after the upgrade converges it to the platform scope
        var (holderId, bystanderId) = Arrange(c =>
        {
            var superuser = AddRole(c, AppRoles.Superuser, role => role.Scope = RoleScope.Tenant);
            return (AddUser(c, "holder@example.com", superuser.Id), AddUser(c, "bystander@example.com"));
        });
        string? stampAtEviction = null;
        _hybridCache.When(h => h.RemoveAsync(CacheKeys.SecurityStamp(holderId), Arg.Any<CancellationToken>()))
            .Do(_ => stampAtEviction = StampOf(holderId));

        await SeedRolesAsync();

        var superuserRole = Read(c => c.Roles.AsNoTracking().Single(r => r.Name == AppRoles.Superuser));
        Assert.Equal(RoleScope.Platform, superuserRole.Scope);
        Assert.True(superuserRole.GrantsAllPermissions);
        AssertRotated(holderId);
        AssertNotRotated(bystanderId);
        await AssertEvicted(holderId);
        await AssertNotEvicted(bystanderId);
        // Evicted only after the rotated stamp was saved, so no request can re-cache the old one
        Assert.Equal(StampOf(holderId), stampAtEviction);
    }

    [Fact]
    public async Task ScopeChangedFromPlatformToTenant_RotatesHolders()
    {
        var holderId = Arrange(c =>
        {
            var admin = AddRole(c, AppRoles.Admin, role => role.Scope = RoleScope.Platform);
            return AddUser(c, "holder@example.com", admin.Id);
        });

        await SeedRolesAsync();

        Assert.Equal(RoleScope.Tenant, Read(c => c.Roles.Single(r => r.Name == AppRoles.Admin).Scope));
        AssertRotated(holderId);
        await AssertEvicted(holderId);
    }

    [Fact]
    public async Task GrantsAllTurnedOn_RotatesHolders()
    {
        var holderId = Arrange(c =>
        {
            var superuser = AddRole(c, AppRoles.Superuser, role => role.GrantsAllPermissions = false);
            return AddUser(c, "holder@example.com", superuser.Id);
        });

        await SeedRolesAsync();

        Assert.True(Read(c => c.Roles.Single(r => r.Name == AppRoles.Superuser).GrantsAllPermissions));
        AssertRotated(holderId);
        await AssertEvicted(holderId);
    }

    [Fact]
    public async Task GrantsAllTurnedOff_RotatesHoldersWithoutAborting()
    {
        // A stored Admin row flagged grants-all converges before the abort check runs
        var holderId = Arrange(c =>
        {
            var admin = AddRole(c, AppRoles.Admin, role => role.GrantsAllPermissions = true);
            return AddUser(c, "holder@example.com", admin.Id);
        });

        await SeedRolesAsync();

        Assert.False(Read(c => c.Roles.Single(r => r.Name == AppRoles.Admin).GrantsAllPermissions));
        AssertRotated(holderId);
        await AssertEvicted(holderId);
    }

    [Fact]
    public async Task RankOnlyDrift_ConvergesWithoutRotation()
    {
        // The rank Admin stored before ranks were gapped. Admin's default permissions are already
        // stored, so the default-permission seeding adds no claim. Every Identity claim write also
        // gives the role a new concurrency stamp, so without them the stamp asserted below could
        // change without the convergence
        var (adminId, holderId) = Arrange(c =>
        {
            var admin = AddRole(c, AppRoles.Admin, role => role.Rank = 2);
            AddClaims(c, admin.Id, AdminDefaults);
            return (admin.Id, AddUser(c, "holder@example.com", admin.Id));
        });
        var roleStampBefore = Read(c => c.Roles.Single(r => r.Id == adminId).ConcurrencyStamp);

        await SeedRolesAsync();

        var admin = Read(c => c.Roles.AsNoTracking().Single(r => r.Id == adminId));
        Assert.Equal(200, admin.Rank);
        Assert.Equal(AdminDefaults.Order(StringComparer.Ordinal), PermissionsOf(adminId));
        // The convergence gives the role a new concurrency stamp like an Identity role update, so
        // a concurrent edit of the role read before it fails instead of reverting the rank
        Assert.NotEqual(roleStampBefore, admin.ConcurrencyStamp);
        AssertNotRotated(holderId);
        await AssertNoCacheEvictions();
    }

    [Fact]
    public async Task UngappedRanks_ConvergeToTheGappedRanksAndLeaveCustomRolesAlone()
    {
        // A database seeded before ranks were gapped: Superuser 3, Admin 2, User 1, custom 0. A
        // custom role ranked by an administrator keeps its rank: only built-in roles converge.
        var (holderId, supportId) = Arrange(c =>
        {
            var superuser = AddRole(c, AppRoles.Superuser, role => role.Rank = 3);
            AddRole(c, AppRoles.Admin, role => role.Rank = 2);
            AddRole(c, AppRoles.User, role => role.Rank = 1);
            var support = AddRole(c, "Support", role => role.Rank = 150);
            return (AddUser(c, "holder@example.com", superuser.Id), support.Id);
        });

        await SeedRolesAsync();

        var ranks = Read(c => c.Roles.AsNoTracking().ToDictionary(r => r.Name!, r => r.Rank));
        Assert.Equal(300, ranks[AppRoles.Superuser]);
        Assert.Equal(200, ranks[AppRoles.Admin]);
        Assert.Equal(100, ranks[AppRoles.User]);
        Assert.Equal(150, Read(c => c.Roles.AsNoTracking().Single(r => r.Id == supportId).Rank));
        // The rank is resolved per request and never carried in a token or cache entry
        AssertNotRotated(holderId);
        await AssertNoCacheEvictions();
    }

    #endregion

    #region Abort

    [Theory]
    [InlineData(300)]
    [InlineData(301)]
    [InlineData(-1)]
    public async Task TenantRoleWithOutOfRangeRank_AbortsStartupNamingTheRole(int rank)
    {
        Arrange(c => AddRole(c, "Support", role => role.Rank = rank));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(SeedRolesAsync);

        Assert.Contains($"'Support' ({rank})", exception.Message);
        Assert.Contains("below 300", exception.Message);
        Assert.DoesNotContain(AppRoles.Admin, exception.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(299)]
    public async Task TenantRoleWithInRangeRank_DoesNotAbort(int rank)
    {
        Arrange(c => AddRole(c, "Support", role => role.Rank = rank));

        var exception = await Record.ExceptionAsync(SeedRolesAsync);

        Assert.Null(exception);
    }

    [Fact]
    public async Task OutOfRangeBuiltInTenantRank_IsConvergedBeforeTheRankCheck()
    {
        // A hand-edited Admin rank is converged to its definition first, so it never aborts
        Arrange(c => AddRole(c, AppRoles.Admin, role => role.Rank = 500));

        var exception = await Record.ExceptionAsync(SeedRolesAsync);

        Assert.Null(exception);
        Assert.Equal(200, Read(c => c.Roles.Single(r => r.Name == AppRoles.Admin).Rank));
    }

    [Fact]
    public async Task StoredPlatformRoleBelowTheDefinitions_DoesNotLowerTheTenantCeiling()
    {
        // A stored platform-scope row outside the definitions is a manual edit; the tenant rank
        // ceiling comes from the platform definitions, so the built-in tenant roles still pass
        Arrange(c => AddRole(c, "Operator", role =>
        {
            role.Scope = RoleScope.Platform;
            role.Rank = 50;
        }));

        var exception = await Record.ExceptionAsync(SeedRolesAsync);

        Assert.Null(exception);
    }

    [Fact]
    public async Task TenantRoleGrantingAllPermissions_AbortsStartupNamingTheRole()
    {
        Arrange(c => AddRole(c, "LegacyOwner", role => role.GrantsAllPermissions = true));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(SeedRolesAsync);

        Assert.Contains("'LegacyOwner'", exception.Message);
        Assert.DoesNotContain(AppRoles.Superuser, exception.Message);
    }

    [Fact]
    public async Task UnknownStoredScope_AbortsStartupNamingTheRoleBeforeAnyWrite()
    {
        // A value that is neither name (here a number, the shape InMemory can store; on PostgreSQL
        // also an unknown name, which EF cannot read back at all)
        Arrange(c => AddRole(c, "Ops", role => role.Scope = (RoleScope)7));

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(SeedRolesAsync);

        Assert.Contains("'Ops'", exception.Message);
        Assert.Contains("'Tenant'", exception.Message);
        // Checked before the built-in roles are created or converged
        Assert.Equal(["Ops"], Read(c => c.Roles.Select(r => r.Name).ToList()));
    }

    [Fact]
    public async Task PlatformRoleGrantingAllPermissions_DoesNotAbort()
    {
        Arrange(c => AddRole(c, "Operator", role =>
        {
            role.Scope = RoleScope.Platform;
            role.GrantsAllPermissions = true;
        }));

        var exception = await Record.ExceptionAsync(SeedRolesAsync);

        Assert.Null(exception);
    }

    #endregion

    #region Revocation

    [Fact]
    public async Task PlatformPermissionsOnTenantRoles_AreRevokedWithRotationAuditAndWarning()
    {
        var ids = Arrange(c =>
        {
            var admin = AddRole(c, AppRoles.Admin);
            var ops = AddRole(c, "Ops");
            var superuser = AddRole(c, AppRoles.Superuser);
            AddClaims(c, admin.Id, AppPermissions.Users.View, AppPermissions.OAuthProviders.Manage,
                AppPermissions.Jobs.View, AppPermissions.Jobs.View, "legacy.permission");
            AddClaims(c, ops.Id, AppPermissions.Jobs.Manage);
            AddClaims(c, superuser.Id, AppPermissions.Jobs.View);
            return new
            {
                Admin = admin.Id,
                Ops = ops.Id,
                Superuser = superuser.Id,
                AdminHolder = AddUser(c, "admin-holder@example.com", admin.Id),
                BothHolder = AddUser(c, "both-holder@example.com", admin.Id, ops.Id),
                Bystander = AddUser(c, "bystander@example.com", superuser.Id)
            };
        });

        await SeedRolesAsync();

        // Only platform-scope claims on tenant-scope roles are removed: tenant claims and inert
        // unknown values stay, and the platform-scope role keeps its platform claim
        Assert.Equal(AdminDefaults.Append("legacy.permission").Order(StringComparer.Ordinal), PermissionsOf(ids.Admin));
        Assert.Empty(PermissionsOf(ids.Ops));
        Assert.Equal([AppPermissions.Jobs.View], PermissionsOf(ids.Superuser));

        AssertRotated(ids.AdminHolder);
        AssertRotated(ids.BothHolder);
        AssertNotRotated(ids.Bystander);
        await AssertEvicted(ids.AdminHolder);
        await AssertEvicted(ids.BothHolder);
        await AssertNotEvicted(ids.Bystander);

        var events = Read(c => c.AuditEvents.AsNoTracking().ToList());
        Assert.Equal(2, events.Count);
        Assert.All(events, e =>
        {
            Assert.Equal(AuditActions.SystemRevokePlatformPermissions, e.Action);
            Assert.Null(e.UserId);
            Assert.Equal(AuditTargetTypes.Role, e.TargetEntityType);
            Assert.Equal(_timeProvider.GetUtcNow().UtcDateTime, e.CreatedAt);
        });
        Assert.Equal("""{"role":"Admin","permissions":["jobs.view","oauth_providers.manage"]}""",
            Assert.Single(events, e => e.TargetEntityId == ids.Admin).Metadata);
        Assert.Equal("""{"role":"Ops","permissions":["jobs.manage"]}""",
            Assert.Single(events, e => e.TargetEntityId == ids.Ops).Metadata);

        var warnings = _sink.Events.Where(e => e.Level == LogEventLevel.Warning).Select(e => e.RenderMessage()).ToList();
        Assert.Equal(2, warnings.Count);
        Assert.Single(warnings, w => w.Contains(ids.Admin.ToString()) && w.Contains("jobs.view")
                                     && w.Contains("oauth_providers.manage"));
        Assert.Single(warnings, w => w.Contains(ids.Ops.ToString()) && w.Contains("jobs.manage"));
        // No PII: user names never reach the logs
        Assert.DoesNotContain(_sink.Events, e => e.RenderMessage().Contains("@example.com"));
    }

    [Fact]
    public async Task SecondRunAfterRevocation_DoesNothing()
    {
        var holderId = Arrange(c =>
        {
            var ops = AddRole(c, "Ops");
            AddClaims(c, ops.Id, AppPermissions.Users.View, AppPermissions.Jobs.View);
            return AddUser(c, "holder@example.com", ops.Id);
        });
        await SeedRolesAsync();
        var stampAfterFirstRun = StampOf(holderId);
        var warningsAfterFirstRun = _sink.Events.Count(e => e.Level == LogEventLevel.Warning);
        _hybridCache.ClearReceivedCalls();

        await SeedRolesAsync();

        Assert.Single(Read(c => c.AuditEvents.ToList()));
        Assert.Equal(stampAfterFirstRun, StampOf(holderId));
        Assert.Equal(warningsAfterFirstRun, _sink.Events.Count(e => e.Level == LogEventLevel.Warning));
        await AssertNoCacheEvictions();
    }

    [Fact]
    public async Task PlatformPermissionUnderAnotherClaimType_IsLeftAlone()
    {
        var opsId = Arrange(c =>
        {
            var ops = AddRole(c, "Ops");
            c.RoleClaims.Add(new IdentityRoleClaim<Guid>
            {
                RoleId = ops.Id,
                ClaimType = "other",
                ClaimValue = AppPermissions.Jobs.View
            });
            return ops.Id;
        });

        await SeedRolesAsync();

        Assert.Single(Read(c => c.RoleClaims.Where(rc => rc.RoleId == opsId).ToList()));
        Assert.Empty(Read(c => c.AuditEvents.ToList()));
    }

    #endregion

    #region Concurrent holder changes

    [Fact]
    public async Task Convergence_HolderChangedConcurrently_RetriesFromFreshRowsAndRotates()
    {
        var holderId = Arrange(c =>
        {
            var superuser = AddRole(c, AppRoles.Superuser, role => role.Scope = RoleScope.Tenant);
            return AddUser(c, "holder@example.com", superuser.Id);
        });
        var concurrentUserWrites = new ConcurrentUserWriteInterceptor();
        concurrentUserWrites.ConflictOnNextSaves(ConcurrentlyFailSignIn);

        await SeedRolesAsync(concurrentUserWrites);

        Assert.Equal(1, concurrentUserWrites.Conflicts);
        Assert.Equal(RoleScope.Platform, Read(c => c.Roles.Single(r => r.Name == AppRoles.Superuser).Scope));
        // The concurrent write is kept and the holder is still rotated
        Assert.Equal(1, Read(c => c.Users.AsNoTracking().Single(u => u.Id == holderId).AccessFailedCount));
        AssertRotated(holderId);
        await AssertEvicted(holderId);
    }

    [Fact]
    public async Task Revocation_HolderChangedConcurrently_RetriesFromFreshRowsAndRevokesOnce()
    {
        var (opsId, holderId) = Arrange(c =>
        {
            var ops = AddRole(c, "Ops");
            AddClaims(c, ops.Id, AppPermissions.Users.View, AppPermissions.Jobs.View);
            return (ops.Id, AddUser(c, "holder@example.com", ops.Id));
        });
        var concurrentUserWrites = new ConcurrentUserWriteInterceptor();
        concurrentUserWrites.ConflictOnNextSaves(ConcurrentlyFailSignIn);

        await SeedRolesAsync(concurrentUserWrites);

        Assert.Equal(1, concurrentUserWrites.Conflicts);
        Assert.Equal([AppPermissions.Users.View], PermissionsOf(opsId));
        // One audit event and one Warning: what the failed save carried was saved once
        Assert.Equal("""{"role":"Ops","permissions":["jobs.view"]}""",
            Assert.Single(Read(c => c.AuditEvents.AsNoTracking().ToList())).Metadata);
        Assert.Single(_sink.Events, e => e.Level == LogEventLevel.Warning);
        Assert.Equal(1, Read(c => c.Users.AsNoTracking().Single(u => u.Id == holderId).AccessFailedCount));
        AssertRotated(holderId);
        await AssertEvicted(holderId);
    }

    [Fact]
    public async Task Convergence_HolderKeepsChangingConcurrently_AbortsStartupNamingTheRole()
    {
        var holderId = Arrange(c =>
        {
            var superuser = AddRole(c, AppRoles.Superuser, role => role.Scope = RoleScope.Tenant);
            return AddUser(c, "holder@example.com", superuser.Id);
        });
        var concurrentUserWrites = new ConcurrentUserWriteInterceptor();
        concurrentUserWrites.ConflictOnNextSaves(ConcurrentlyFailSignIn, saves: int.MaxValue);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => SeedRolesAsync(concurrentUserWrites));

        Assert.Contains("'Superuser'", exception.Message);
        // Three saves of the holder's chunk in each of three attempts
        Assert.Equal(9, concurrentUserWrites.Conflicts);
        Assert.Equal(RoleScope.Tenant, Read(c => c.Roles.Single(r => r.Name == AppRoles.Superuser).Scope));
        AssertNotRotated(holderId);
        await AssertNoCacheEvictions();
    }

    [Fact]
    public async Task Revocation_HolderKeepsChangingConcurrently_AbortsStartupNamingTheRole()
    {
        var (opsId, holderId) = Arrange(c =>
        {
            var ops = AddRole(c, "Ops");
            AddClaims(c, ops.Id, AppPermissions.Jobs.View);
            return (ops.Id, AddUser(c, "holder@example.com", ops.Id));
        });
        var concurrentUserWrites = new ConcurrentUserWriteInterceptor();
        concurrentUserWrites.ConflictOnNextSaves(ConcurrentlyFailSignIn, saves: int.MaxValue);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => SeedRolesAsync(concurrentUserWrites));

        Assert.Contains("'Ops'", exception.Message);
        Assert.Equal(9, concurrentUserWrites.Conflicts);
        Assert.Equal([AppPermissions.Jobs.View], PermissionsOf(opsId));
        Assert.Empty(Read(c => c.AuditEvents.ToList()));
        AssertNotRotated(holderId);
        await AssertNoCacheEvictions();
    }

    #endregion

    #region PostgreSQL storage

    [PostgresFact]
    public async Task Postgres_DefaultsCustomRoleToTenantRankZeroAndStoresExactScopeNames()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        var id = Guid.NewGuid();
        // Omit Scope and Rank at the SQL boundary so CLR defaults cannot mask missing database defaults.
        await context.Database.ExecuteSqlAsync(
            $"""INSERT INTO auth."Roles" ("Id", "Name", "NormalizedName") VALUES ({id}, 'Support', 'SUPPORT')""");

        var custom = await context.Roles.AsNoTracking().SingleAsync(r => r.Id == id);
        Assert.Equal(RoleScope.Tenant, custom.Scope);
        Assert.Equal(0, custom.Rank);
        await SeedStoredRolesAsync(context);

        var stored = await context.Database.SqlQueryRaw<string>(
            """SELECT "Scope" AS "Value" FROM auth."Roles" """).ToListAsync();
        Assert.Contains("Tenant", stored);
        Assert.Contains("Platform", stored);
        Assert.All(stored, scope => Assert.True(scope is "Tenant" or "Platform"));
        Assert.Equal(RoleScope.Platform, await context.Roles.AsNoTracking()
            .Where(r => r.Name == AppRoles.Superuser).Select(r => r.Scope).SingleAsync());
    }

    [PostgresTheory]
    [InlineData("")]
    [InlineData("tenant")]
    [InlineData("1")]
    [InlineData("Unknown")]
    public async Task Postgres_InvalidStoredScopeAbortsBeforeWritingBuiltInRoles(string scope)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        // EF can normalize or reject malformed enum values, so insert the actual database text.
        await context.Database.ExecuteSqlAsync(
            $"""INSERT INTO auth."Roles" ("Id", "Name", "NormalizedName", "Scope") VALUES ({Guid.NewGuid()}, 'Ops', 'OPS', {scope})""");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => SeedStoredRolesAsync(context));

        Assert.Contains("'Ops'", exception.Message);
        Assert.Contains("'Tenant'", exception.Message);
        Assert.Equal(2, await context.Roles.CountAsync());
    }

    [PostgresTheory]
    [InlineData(-1)]
    [InlineData(300)]
    public async Task Postgres_OutOfRangeStoredRankAbortsStartup(int rank)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        await context.Database.ExecuteSqlAsync(
            $"""INSERT INTO auth."Roles" ("Id", "Name", "NormalizedName", "Rank") VALUES ({Guid.NewGuid()}, 'Support', 'SUPPORT', {rank})""");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => SeedStoredRolesAsync(context));

        Assert.Contains($"'Support' ({rank})", exception.Message);
    }

    #endregion

    #region Helpers

    /// <summary>Runs the role seeding as startup does, on a fresh context (a new scope).</summary>
    private Task SeedRolesAsync() => SeedRolesAsync([]);

    /// <summary>
    /// Runs the role seeding as startup does, on a fresh context (a new scope) with the given
    /// interceptors.
    /// </summary>
    private Task SeedRolesAsync(params IInterceptor[] interceptors) =>
        SeedStoredRolesAsync(CreateContext(interceptors));

    private async Task SeedStoredRolesAsync(MyProjectDbContext dbContext)
    {
        using var roleManager = new RoleManager<ApplicationRole>(
            new RoleStore<ApplicationRole, MyProjectDbContext, Guid>(dbContext),
            [new RoleValidator<ApplicationRole>()],
            new UpperInvariantLookupNormalizer(),
            new IdentityErrorDescriber(),
            NullLogger<RoleManager<ApplicationRole>>.Instance);

        await ApplicationBuilderExtensions.SeedRolesAsync(roleManager, dbContext, _hybridCache, _timeProvider,
            _logger);
    }

    private MyProjectDbContext CreateContext(params IInterceptor[] interceptors)
    {
        var options = new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseInMemoryDatabase(_databaseName, _databaseRoot)
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .AddInterceptors(interceptors)
            .Options;

        var context = new MyProjectDbContext(options);
        _contexts.Add(context);
        return context;
    }

    /// <summary>
    /// A failed sign-in of the user committed by another request: it bumps the failed-access count
    /// and, like every Identity user update, the concurrency stamp.
    /// </summary>
    private async Task ConcurrentlyFailSignIn(Guid userId)
    {
        var other = CreateContext();
        var user = await other.Users.SingleAsync(u => u.Id == userId);
        user.AccessFailedCount++;
        user.ConcurrencyStamp = Guid.NewGuid().ToString();
        await other.SaveChangesAsync();
    }

    /// <summary>Arranges persisted state on a fresh context and saves it.</summary>
    private T Arrange<T>(Func<MyProjectDbContext, T> arrange)
    {
        var context = CreateContext();
        var result = arrange(context);
        context.SaveChanges();
        return result;
    }

    /// <summary>Reads persisted state through a fresh context.</summary>
    private T Read<T>(Func<MyProjectDbContext, T> read) => read(CreateContext());

    /// <summary>
    /// Adds a role whose metadata comes from its definition for built-in names (custom names get
    /// a tenant-scope rank-0 role), then applies <paramref name="customize"/>.
    /// </summary>
    private static ApplicationRole AddRole(MyProjectDbContext context, string name,
        Action<ApplicationRole>? customize = null)
    {
        var role = TestRoles.Create(name);
        role.ConcurrencyStamp = Guid.NewGuid().ToString();
        customize?.Invoke(role);
        context.Roles.Add(role);
        return role;
    }

    private static void AddClaims(MyProjectDbContext context, Guid roleId, params string[] permissions)
    {
        foreach (var permission in permissions)
        {
            context.RoleClaims.Add(new IdentityRoleClaim<Guid>
            {
                RoleId = roleId,
                ClaimType = AppPermissions.ClaimType,
                ClaimValue = permission
            });
        }
    }

    private static Guid AddUser(MyProjectDbContext context, string userName, params Guid[] roleIds)
    {
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = userName,
            NormalizedUserName = userName.ToUpperInvariant(),
            SecurityStamp = OriginalStamp,
            ConcurrencyStamp = OriginalStamp
        };
        context.Users.Add(user);

        foreach (var roleId in roleIds)
        {
            context.UserRoles.Add(new IdentityUserRole<Guid> { UserId = user.Id, RoleId = roleId });
        }

        return user.Id;
    }

    private IReadOnlyList<string> PermissionsOf(Guid roleId) => Read(c => c.RoleClaims
        .Where(rc => rc.RoleId == roleId && rc.ClaimType == AppPermissions.ClaimType)
        .Select(rc => rc.ClaimValue!)
        .AsEnumerable()
        .Order(StringComparer.Ordinal)
        .ToList());

    private string? StampOf(Guid userId) => Read(c => c.Users.AsNoTracking().Single(u => u.Id == userId).SecurityStamp);

    private void AssertRotated(Guid userId)
    {
        var user = Read(c => c.Users.AsNoTracking().Single(u => u.Id == userId));
        Assert.NotEqual(OriginalStamp, user.SecurityStamp);
        Assert.NotEqual(OriginalStamp, user.ConcurrencyStamp);
    }

    private void AssertNotRotated(Guid userId) => Assert.Equal(OriginalStamp, StampOf(userId));

    /// <summary>Asserts both cache entries of the user were evicted once, with a non-cancellable token.</summary>
    private async Task AssertEvicted(Guid userId)
    {
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.SecurityStamp(userId), CancellationToken.None);
        await _hybridCache.Received(1).RemoveAsync(CacheKeys.User(userId), CancellationToken.None);
    }

    private async Task AssertNotEvicted(Guid userId)
    {
        await _hybridCache.DidNotReceive().RemoveAsync(CacheKeys.SecurityStamp(userId), Arg.Any<CancellationToken>());
        await _hybridCache.DidNotReceive().RemoveAsync(CacheKeys.User(userId), Arg.Any<CancellationToken>());
    }

    private async Task AssertNoCacheEvictions()
        => await _hybridCache.DidNotReceive().RemoveAsync(Arg.Any<string>(), Arg.Any<CancellationToken>());

    #endregion
}
