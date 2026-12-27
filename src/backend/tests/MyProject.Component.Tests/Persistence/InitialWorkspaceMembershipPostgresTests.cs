using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Cookies;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Authentication;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Application.Features.Email;
using MyProject.Application.Features.FileStorage;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Admin.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Features.Authentication.Services.ExternalProviders;
using MyProject.Infrastructure.Features.Email.Options;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Telemetry;
using MyProject.Infrastructure.Tenancy.Audit;
using MyProject.Infrastructure.Tenancy.Directory;
using MyProject.Shared;
using Npgsql;

namespace MyProject.Component.Tests.Persistence;

/// <summary>
/// Initial workspace membership on account creation, run by the restricted runtime login against every forced row
/// security artifact. In one-workspace mode, self registration, first external sign-in and administrative creation each
/// commit the account, an unassigned non-owner membership and its receipt together. A legacy installation (no record) or a
/// multi-workspace installation enrols nobody, and nothing that acts on an existing account enrols it. No creation path
/// grants a global role, although the built-in User role exists.
/// </summary>
public sealed class InitialWorkspaceMembershipPostgresTests
{
    private const string Email = "new-account@example.com";
    private const string Password = "Password1";
    private const string Provider = "Google";
    private const string ProviderKey = "google-123";
    private const string RedirectUri = "https://example.com/oauth/callback";

    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly Guid _workspace = Guid.NewGuid();
    private readonly Guid _other = Guid.NewGuid();
    private readonly Guid _userRole = Guid.NewGuid();
    private readonly Guid _support = Guid.NewGuid();

    // The administrator who creates accounts administratively, excluded from the account and grant assertions
    private readonly Guid _admin = Guid.NewGuid();
    private readonly ITokenSessionService _tokens = Substitute.For<ITokenSessionService>();

    public enum Mode
    {
        Legacy,
        Multiple
    }

    public enum Creation
    {
        Registration,
        ExternalSignIn,
        AdminCreation
    }

    public InitialWorkspaceMembershipPostgresTests() =>
        _tokens.GenerateTokensAsync(Arg.Any<ApplicationUser>(), Arg.Any<bool>(), Arg.Any<bool>(), Arg.Any<DateTimeOffset?>())
            .Returns(new AuthenticationOutput("access", "refresh"));

    [PostgresTheory]
    [InlineData(Creation.Registration)]
    [InlineData(Creation.ExternalSignIn)]
    [InlineData(Creation.AdminCreation)]
    public async Task Create_SingleWorkspace_CommitsAccountWithUnassignedMembershipAndReceipt(Creation creation)
    {
        await using var database = await SeedAsync(single: true);
        await using var db = Runtime(database);
        using var users = new ScriptedUserManager(db);

        var userId = await CreateAsync(creation, database, db, users);

        await using var verify = Admin(database);
        var membership = Assert.Single(await verify.Set<WorkspaceMembership>().AsNoTracking().ToListAsync());
        Assert.Equal((_workspace, userId, false, false, (Guid?)null),
            (membership.TenantId, membership.UserId, membership.IsOwner, membership.IsSuspended,
                membership.OwnerApprovedAfterLockId));
        Assert.Empty(await verify.Set<WorkspaceRoleAssignment>().ToListAsync());
        var receipt = Assert.Single(await verify.Set<WorkspaceAuditEvent>().AsNoTracking().ToListAsync());
        Assert.Equal((_workspace, membership.Id, InitialWorkspaceMembership.EnrolledAction, (Guid?)membership.Id,
                _clock.GetUtcNow().UtcDateTime),
            (receipt.TenantId, receipt.ActorMembershipId, receipt.Action, receipt.TargetId, receipt.OccurredAt));
        // No global role is granted and no workspace role is chosen by name.
        Assert.Empty(await verify.UserRoles.Where(ur => ur.UserId != _admin).ToListAsync());
        await GlobalAuthorityAssertions.AssertNoGlobalAuthorityAsync(verify, userId);
    }

    [PostgresTheory]
    [InlineData(Mode.Legacy, Creation.Registration)]
    [InlineData(Mode.Legacy, Creation.ExternalSignIn)]
    [InlineData(Mode.Legacy, Creation.AdminCreation)]
    [InlineData(Mode.Multiple, Creation.Registration)]
    [InlineData(Mode.Multiple, Creation.ExternalSignIn)]
    [InlineData(Mode.Multiple, Creation.AdminCreation)]
    public async Task Create_LegacyOrMultipleWorkspaces_CreatesAccountWithoutMembership(Mode mode, Creation creation)
    {
        await using var database = await SeedAsync(single: mode == Mode.Legacy ? null : false);
        await using var db = Runtime(database);
        using var users = new ScriptedUserManager(db);

        var userId = await CreateAsync(creation, database, db, users);

        await using var verify = Admin(database);
        Assert.Equal(userId, Assert.Single(await verify.Users.Where(u => u.Id != _admin).Select(u => u.Id).ToListAsync()));
        await GlobalAuthorityAssertions.AssertNoGlobalAuthorityAsync(verify, userId);
        Assert.Empty(await verify.Set<WorkspaceMembership>().ToListAsync());
        Assert.Empty(await verify.Set<WorkspaceAuditEvent>().ToListAsync());
    }

    [PostgresFact]
    public async Task Register_FailsAfterUserSaved_RollsBackAccountAndMembership()
    {
        await using var database = await SeedAsync(single: true);
        await using var db = Runtime(database);
        using var users = new ScriptedUserManager(db);
        users.AfterCreate = () => Task.FromResult(IdentityResult.Failed(new IdentityError { Code = "CreateError" }));

        var failed = await Registration(db, users).Register(RegisterInput());

        Assert.Equal(ErrorMessages.Auth.RegistrationInvalid, failed.Error);
        await using (var verify = Admin(database))
        {
            Assert.Empty(await verify.Users.Where(u => u.Id != _admin).ToListAsync());
            Assert.Empty(await verify.Set<WorkspaceMembership>().ToListAsync());
            Assert.Empty(await verify.Set<WorkspaceAuditEvent>().ToListAsync());
        }

        users.AfterCreate = null;
        var retried = await Registration(db, users).Register(RegisterInput());

        Assert.True(retried.IsSuccess);
        await AssertEnrolledOnceAsync(database, retried.Value);
    }

    [PostgresFact]
    public async Task Register_MembershipInsertFails_RollsBackAccount()
    {
        await using var database = await SeedAsync(single: true);
        // The owner-applied policies stay; a trigger stands in for any failure of the membership statement.
        await ExecuteAsync(database, """
            CREATE FUNCTION auth.refuse_membership() RETURNS trigger LANGUAGE plpgsql AS
            $$ BEGIN RAISE EXCEPTION 'refused'; END $$;
            CREATE TRIGGER refuse BEFORE INSERT ON auth."WorkspaceMemberships"
            FOR EACH ROW EXECUTE FUNCTION auth.refuse_membership();
            """);
        await using var db = Runtime(database);
        using var users = new ScriptedUserManager(db);

        await Assert.ThrowsAnyAsync<Exception>(() => Registration(db, users).Register(RegisterInput()));

        await using var verify = Admin(database);
        Assert.Empty(await verify.Users.Where(u => u.Id != _admin).ToListAsync());
        Assert.Empty(await verify.UserRoles.Where(ur => ur.UserId != _admin).ToListAsync());
        Assert.Empty(await verify.Set<WorkspaceMembership>().ToListAsync());
        Assert.Empty(await verify.Set<WorkspaceAuditEvent>().ToListAsync());
    }

    [PostgresFact]
    public async Task Register_ConcurrentSharedWorkspaceLock_DoesNotSerializeIndependentSignups()
    {
        await using var database = await SeedAsync(single: true);
        await using var holder = new NpgsqlConnection(database.AdminConnectionString);
        await holder.OpenAsync();
        await using var held = await holder.BeginTransactionAsync();
        await using var lockWorkspace = new NpgsqlCommand(
            """SELECT 1 FROM auth."Workspaces" WHERE "Id" = @id FOR SHARE""", holder, held);
        lockWorkspace.Parameters.AddWithValue("id", _workspace);
        Assert.Equal(1, await lockWorkspace.ExecuteScalarAsync());

        await using var db = Runtime(database);
        using var users = new ScriptedUserManager(db);
        var result = await Registration(db, users).Register(RegisterInput());

        Assert.True(result.IsSuccess);
        await AssertEnrolledOnceAsync(database, result.Value);
    }

    [PostgresFact]
    public async Task Register_WorkspaceLockHeld_BoundsEachWaitAndRetriesFromAFreshAttempt()
    {
        await using var database = await SeedAsync(single: true);
        await using var holder = new NpgsqlConnection(database.AdminConnectionString);
        await holder.OpenAsync();
        await using var held = await holder.BeginTransactionAsync();
        await using (var lockWorkspace = new NpgsqlCommand(
            """SELECT 1 FROM auth."Workspaces" WHERE "Id" = @id FOR UPDATE""", holder, held))
        {
            lockWorkspace.Parameters.AddWithValue("id", _workspace);
            await lockWorkspace.ExecuteScalarAsync();
        }

        await using var db = Runtime(database);
        using var users = new ScriptedUserManager(db);
        var attempts = 0;
        users.AfterCreate = () =>
        {
            Interlocked.Increment(ref attempts);
            return Task.FromResult(IdentityResult.Success);
        };
        var registration = Registration(db, users).Register(RegisterInput());

        // The first attempt gives up its wait after the bound (55P03), rolls back and the execution strategy starts the
        // last allowed attempt, which takes the lock once it is released.
        for (var poll = 0; Volatile.Read(ref attempts) < 2 && poll < 200; poll++)
        {
            await Task.Delay(100);
        }
        Assert.True(Volatile.Read(ref attempts) >= 2);
        Assert.False(registration.IsCompleted);
        await using (var verify = Admin(database))
        {
            Assert.Empty(await verify.Users.Where(u => u.Id != _admin).ToListAsync());
        }

        await held.RollbackAsync();
        var result = await registration.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.True(result.IsSuccess);
        await AssertEnrolledOnceAsync(database, result.Value);
    }

    [PostgresTheory]
    [InlineData(Creation.Registration)]
    [InlineData(Creation.ExternalSignIn)]
    [InlineData(Creation.AdminCreation)]
    public async Task Create_WorkspaceLockHeldThroughout_FailsAfterBoundedAttemptsWithoutOrphans(Creation creation)
    {
        await using var database = await SeedAsync(single: true);
        await using var holder = new NpgsqlConnection(database.AdminConnectionString);
        await holder.OpenAsync();
        await using var held = await holder.BeginTransactionAsync();
        await using (var lockWorkspace = new NpgsqlCommand(
            """SELECT 1 FROM auth."Workspaces" WHERE "Id" = @id FOR UPDATE""", holder, held))
        {
            lockWorkspace.Parameters.AddWithValue("id", _workspace);
            await lockWorkspace.ExecuteScalarAsync();
        }

        await using var db = Runtime(database);
        using var users = new ScriptedUserManager(db);
        var attempts = 0;
        users.AfterCreate = () =>
        {
            Interlocked.Increment(ref attempts);
            return Task.FromResult(IdentityResult.Success);
        };

        // Without the bound the execution strategy repeats the 5 s wait until its retries run out and throws.
        var (error, errorType) = await TryCreateAsync(creation, database, db, users)
            .WaitAsync(TimeSpan.FromSeconds(25));

        // Each path's existing generic creation failure: contention adds no new response.
        Assert.Equal((ExpectedFailure(creation), ErrorType.Validation), (error, errorType));
        Assert.Equal(InitialWorkspaceMembership.LockAttempts, Volatile.Read(ref attempts));
        await using (var verify = Admin(database))
        {
            Assert.Empty(await verify.Users.Where(u => u.Id != _admin).ToListAsync());
            Assert.Empty(await verify.UserRoles.Where(ur => ur.UserId != _admin).ToListAsync());
            Assert.Empty(await verify.UserLogins.ToListAsync());
            Assert.Empty(await verify.Set<WorkspaceMembership>().ToListAsync());
            Assert.Empty(await verify.Set<WorkspaceAuditEvent>().ToListAsync());
        }

        // Nothing of the failed creation blocks the same email once the workspace is free.
        await held.RollbackAsync();
        var userId = await CreateAsync(creation, database, db, users);

        await AssertEnrolledOnceAsync(database, userId);
    }

    /// <summary>
    /// Pins the current eligibility decision: creation enrols an unverified self registrant and a pending administrative
    /// invitation, and admission does not check either, so both are admitted with no grants. Owners see neither address
    /// in the member list until it is verified. Gating admission on verification belongs to the authority reader.
    /// </summary>
    [PostgresTheory]
    [InlineData(Creation.Registration)]
    [InlineData(Creation.AdminCreation)]
    public async Task Create_UnverifiedOrPendingAccount_IsAdmittedWithoutGrants(Creation creation)
    {
        await using var database = await SeedAsync(single: true);
        await using (var seed = Admin(database))
        {
            // Without a recoverable owner the workspace is frozen and admits nobody.
            var owner = Guid.NewGuid();
            seed.Users.Add(new ApplicationUser
            {
                Id = owner,
                UserName = "owner@example.com",
                Email = "owner@example.com",
                EmailConfirmed = true,
                SecurityStamp = "stamp"
            });
            seed.Add(new WorkspaceMembership { TenantId = _workspace, Id = Guid.NewGuid(), UserId = owner, IsOwner = true });
            await seed.SaveChangesAsync();
        }
        await using var db = Runtime(database);
        using var users = new ScriptedUserManager(db);
        var userId = await CreateAsync(creation, database, db, users);

        await using (var verify = Admin(database))
        {
            var account = await verify.Users.SingleAsync(u => u.Id == userId);
            Assert.True(creation == Creation.Registration ? !account.EmailConfirmed : account.InvitedAt is not null);
        }

        await using var read = Runtime(database, retry: false);
        await using var transaction = await read.Database.BeginTransactionAsync();
        await DirectoryTransaction.BindWorkspaceAsync(read, _workspace, CancellationToken.None);
        var authority = await read.ReadBoundWorkspaceAuthorityAsync(userId, _workspace, CancellationToken.None);

        Assert.NotNull(authority);
        Assert.False(authority.IsOwner);
        Assert.Empty(authority.RoleIds);
        Assert.Empty(authority.ToAccess().Permissions);
    }

    [PostgresFact]
    public async Task Register_TransientFailureBeforeCommit_RetriesAndEnrolsOnce()
    {
        await using var database = await SeedAsync(single: true);
        await using var db = Runtime(database);
        using var users = new ScriptedUserManager(db);
        var attempts = 0;
        users.AfterCreate = () => ++attempts == 1
            ? throw FailFirstCommitAfterSuccessInterceptor.CreateTransientException()
            : Task.FromResult(IdentityResult.Success);

        var result = await Registration(db, users).Register(RegisterInput());

        Assert.True(result.IsSuccess);
        Assert.Equal(2, attempts);
        await AssertEnrolledOnceAsync(database, result.Value);
    }

    [PostgresFact]
    public async Task Register_CommitSucceedsButReportsTransientFailure_EnrolsOnce()
    {
        var commitFailure = new FailFirstCommitAfterSuccessInterceptor();
        await using var database = await SeedAsync(single: true);
        await using var db = Runtime(database, commitFailure);
        using var users = new ScriptedUserManager(db);

        var result = await Registration(db, users).Register(RegisterInput());

        Assert.True(commitFailure.Fired);
        Assert.True(result.IsSuccess);
        await AssertEnrolledOnceAsync(database, result.Value);
    }

    [PostgresFact]
    public async Task Register_SuspendedWorkspace_EnrolsWithoutAdmission()
    {
        await using var database = await SeedAsync(single: true, WorkspaceStatus.Suspended);
        await using var db = Runtime(database);
        using var users = new ScriptedUserManager(db);

        var result = await Registration(db, users).Register(RegisterInput());

        Assert.True(result.IsSuccess);
        await AssertEnrolledOnceAsync(database, result.Value);
        await using var admin = Admin(database);
        Assert.Equal(WorkspaceStatus.Suspended, (await admin.Set<Workspace>().SingleAsync(w => w.Id == _workspace)).Status);
    }

    [PostgresFact]
    public async Task ExternalSignIn_ExistingAccountWithoutMembership_LinksWithoutEnrolling()
    {
        await using var database = await SeedAsync(single: true);
        var existing = Guid.NewGuid();
        await using (var seed = Admin(database))
        {
            // A removed member, a pending administrative invitation or an account created before the cutover all look
            // identical here: a verified account without a membership. None of them may be enrolled by signing in.
            seed.Users.Add(new ApplicationUser
            {
                Id = existing,
                UserName = Email,
                NormalizedUserName = Email.ToUpperInvariant(),
                Email = Email,
                NormalizedEmail = Email.ToUpperInvariant(),
                EmailConfirmed = true,
                InvitedAt = _clock.GetUtcNow().UtcDateTime,
                SecurityStamp = "stamp"
            });
            await seed.SaveChangesAsync();
        }

        await using var db = Runtime(database);
        using var users = new ScriptedUserManager(db);
        var result = await SignInExternallyAsync(database, db, users);

        Assert.True(result.IsSuccess);
        Assert.False(result.Value.IsNewUser);
        await using var verify = Admin(database);
        Assert.Null((await verify.Users.SingleAsync(u => u.Id == existing)).InvitedAt);
        Assert.Single(await verify.UserLogins.ToListAsync());
        Assert.Empty(await verify.Set<WorkspaceMembership>().ToListAsync());
        Assert.Empty(await verify.Set<WorkspaceAuditEvent>().ToListAsync());
    }

    [PostgresFact]
    public async Task ResetPassword_PendingInvitationWithoutMembership_CompletesWithoutEnrolling()
    {
        await using var database = await SeedAsync(single: true);
        var invited = Guid.NewGuid();
        await using (var seed = Admin(database))
        {
            // Invitation completion acts on an existing account: it cannot tell a removed member from a new one.
            seed.Users.Add(new ApplicationUser
            {
                Id = invited,
                UserName = Email,
                NormalizedUserName = Email.ToUpperInvariant(),
                Email = Email,
                NormalizedEmail = Email.ToUpperInvariant(),
                EmailConfirmed = true,
                InvitedAt = _clock.GetUtcNow().UtcDateTime,
                SecurityStamp = "stamp"
            });
            await seed.SaveChangesAsync();
        }

        await using var db = Runtime(database);
        using var users = new ScriptedUserManager(db);
        var tokens = Substitute.For<IUserTwoFactorTokenProvider<ApplicationUser>>();
        tokens.ValidateAsync(Arg.Any<string>(), "reset", Arg.Any<UserManager<ApplicationUser>>(),
            Arg.Any<ApplicationUser>()).Returns(true);
        users.RegisterTokenProvider(TokenOptions.DefaultProvider, tokens);
        const string identityToken = "reset";
        var opaque = await new EmailTokenService(db, _clock, AuthOptions())
            .CreateAsync(invited, identityToken, EmailTokenPurpose.PasswordReset, CancellationToken.None);

        var result = await Registration(db, users).ResetPasswordAsync(new ResetPasswordInput(opaque, "NewPassword1"));

        Assert.True(result.IsSuccess);
        await using var verify = Admin(database);
        Assert.Null((await verify.Users.SingleAsync(u => u.Id == invited)).InvitedAt);
        Assert.Empty(await verify.Set<WorkspaceMembership>().ToListAsync());
        Assert.Empty(await verify.Set<WorkspaceAuditEvent>().ToListAsync());
    }

    [PostgresFact]
    public async Task Enrol_PlatformOperator_IsNeverEnrolled()
    {
        await using var database = await SeedAsync(single: true);
        var operatorRole = Guid.NewGuid();
        var account = Guid.NewGuid();
        await using (var seed = Admin(database))
        {
            seed.Roles.Add(new ApplicationRole
            {
                Id = operatorRole,
                Name = "Operator",
                NormalizedName = "OPERATOR",
                Scope = RoleScope.Platform,
                GrantsAllPermissions = true,
                IsSystem = true,
                Rank = 300
            });
            seed.Users.Add(new ApplicationUser { Id = account, UserName = "operator", SecurityStamp = "stamp" });
            seed.UserRoles.Add(new IdentityUserRole<Guid> { UserId = account, RoleId = operatorRole });
            await seed.SaveChangesAsync();
        }

        await using var db = Runtime(database, retry: false);
        await using (var transaction = await db.Database.BeginTransactionAsync())
        {
            Assert.Equal(_workspace, await db.BindInitialWorkspaceAsync(CancellationToken.None));
            Assert.False(await db.EnrolInitialMemberAsync(_workspace, account, Guid.NewGuid(), Guid.NewGuid(),
                _clock.GetUtcNow().UtcDateTime, CancellationToken.None));
            await transaction.CommitAsync();
        }

        await using var verify = Admin(database);
        Assert.Empty(await verify.Set<WorkspaceMembership>().ToListAsync());
        Assert.Empty(await verify.Set<WorkspaceAuditEvent>().ToListAsync());
    }

    [PostgresFact]
    public async Task Enrol_UnboundOrOtherWorkspaceTransaction_IsRefused()
    {
        await using var database = await SeedAsync(single: true);
        var account = Guid.NewGuid();
        await using (var seed = Admin(database))
        {
            seed.Users.Add(new ApplicationUser { Id = account, UserName = "account", SecurityStamp = "stamp" });
            await seed.SaveChangesAsync();
        }

        await using var db = Runtime(database, retry: false);
        await using (var unbound = await db.Database.BeginTransactionAsync())
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.EnrolInitialMemberAsync(_workspace, account,
                Guid.NewGuid(), Guid.NewGuid(), _clock.GetUtcNow().UtcDateTime, CancellationToken.None));
        }

        await using (var bound = await db.Database.BeginTransactionAsync())
        {
            Assert.Equal(_workspace, await db.BindInitialWorkspaceAsync(CancellationToken.None));
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.EnrolInitialMemberAsync(_other, account,
                Guid.NewGuid(), Guid.NewGuid(), _clock.GetUtcNow().UtcDateTime, CancellationToken.None));
        }

        await using var verify = Admin(database);
        Assert.Empty(await verify.Set<WorkspaceMembership>().ToListAsync());
    }

    private async Task AssertEnrolledOnceAsync(PostgresRestrictedRoleDatabase database, Guid userId)
    {
        await using var verify = Admin(database);
        Assert.Equal(userId, Assert.Single(await verify.Users.Where(u => u.Id != _admin).Select(u => u.Id).ToListAsync()));
        var membership = Assert.Single(await verify.Set<WorkspaceMembership>().AsNoTracking().ToListAsync());
        Assert.Equal((_workspace, userId, false), (membership.TenantId, membership.UserId, membership.IsOwner));
        var receipt = Assert.Single(await verify.Set<WorkspaceAuditEvent>().AsNoTracking().ToListAsync());
        Assert.Equal(membership.Id, receipt.ActorMembershipId);
        await GlobalAuthorityAssertions.AssertNoGlobalAuthorityAsync(verify, userId);
    }

    private async Task<Guid> CreateAsync(Creation creation, PostgresRestrictedRoleDatabase database,
        MyProjectDbContext db, ScriptedUserManager users)
    {
        switch (creation)
        {
            case Creation.Registration:
                var registered = await Registration(db, users).Register(RegisterInput());
                Assert.True(registered.IsSuccess);
                return registered.Value;
            case Creation.ExternalSignIn:
                var signedIn = await SignInExternallyAsync(database, db, users);
                Assert.True(signedIn.IsSuccess);
                Assert.True(signedIn.Value.IsNewUser);
                await using (var verify = Admin(database))
                {
                    return await verify.Users.Select(u => u.Id).SingleAsync();
                }
            default:
                await SeedAdministratorAsync(database);
                var created = await Administration(db, users).CreateUserAsync(_admin,
                    new CreateUserInput(Email, "Jane", "Doe"));
                Assert.True(created.IsSuccess);
                return created.Value;
        }
    }

    /// <summary>Stores, once, the administrator account holding a platform role with <c>platform.users.manage</c>.</summary>
    private async Task SeedAdministratorAsync(PostgresRestrictedRoleDatabase database)
    {
        await using var seed = Admin(database);
        if (await seed.Users.AnyAsync(u => u.Id == _admin))
        {
            return;
        }

        seed.Users.Add(new ApplicationUser
        {
            Id = _admin,
            UserName = "admin@example.com",
            Email = "admin@example.com",
            EmailConfirmed = true,
            SecurityStamp = "stamp"
        });
        await seed.SaveChangesAsync();
        TestRoles.SeedPlatformAssigned(seed, _admin, "Account administration", AppPermissions.PlatformUsers.Manage);
    }

    private static Error ExpectedFailure(Creation creation) => creation switch
    {
        Creation.Registration => ErrorMessages.Auth.RegisterRoleAssignFailed,
        Creation.ExternalSignIn => ErrorMessages.ExternalAuth.ProviderError,
        _ => ErrorMessages.Admin.CreateUserFailed
    };

    private async Task<(Error? Error, ErrorType? ErrorType)> TryCreateAsync(Creation creation,
        PostgresRestrictedRoleDatabase database, MyProjectDbContext db, ScriptedUserManager users)
    {
        switch (creation)
        {
            case Creation.Registration:
                var registered = await Registration(db, users).Register(RegisterInput());
                Assert.True(registered.IsFailure);
                return (registered.Error, registered.ErrorType);
            case Creation.ExternalSignIn:
                var signedIn = await SignInExternallyAsync(database, db, users);
                Assert.True(signedIn.IsFailure);
                return (signedIn.Error, signedIn.ErrorType);
            default:
                await SeedAdministratorAsync(database);
                var created = await Administration(db, users).CreateUserAsync(_admin,
                    new CreateUserInput(Email, "Jane", "Doe"));
                Assert.True(created.IsFailure);
                return (created.Error, created.ErrorType);
        }
    }

    private static RegisterInput RegisterInput() => new(Email, Password, "Jane", "Doe", null);

    private AuthenticationService Registration(MyProjectDbContext db, UserManager<ApplicationUser> users)
    {
        var authOptions = AuthOptions();
        return new AuthenticationService(
            users,
            IdentityMockHelpers.CreateMockSignInManager(users),
            _clock,
            Substitute.For<IUserContext>(),
            Substitute.For<ITemplatedEmailSender>(),
            new EmailTokenService(db, _clock, authOptions),
            Substitute.For<IAuditService>(),
            _tokens,
            authOptions,
            Options.Create(new EmailOptions
            {
                FromAddress = "noreply@test.com",
                FromName = "Test",
                FrontendBaseUrl = "https://test.example.com"
            }),
            Substitute.For<ILogger<AuthenticationService>>(),
            db,
            new AuthenticationMetrics(new TestMeterFactory()));
    }

    private AdminService Administration(MyProjectDbContext db, UserManager<ApplicationUser> users)
    {
        var authOptions = AuthOptions();
        return new AdminService(
            users,
            IdentityMockHelpers.CreateMockRoleManager(),
            db,
            Substitute.For<HybridCache>(),
            _clock,
            Substitute.For<ITemplatedEmailSender>(),
            new EmailTokenService(db, _clock, authOptions),
            Substitute.For<IAuditService>(),
            new RoleAuthorityResolver(db),
            new PlatformOperatorGuard(db),
            Substitute.For<IFileStorageService>(),
            authOptions,
            Options.Create(new EmailOptions { FrontendBaseUrl = "https://test.example.com" }),
            Substitute.For<ILogger<AdminService>>());
    }

    private async Task<Result<ExternalCallbackOutput>> SignInExternallyAsync(PostgresRestrictedRoleDatabase database,
        MyProjectDbContext db, UserManager<ApplicationUser> users)
    {
        var plainToken = $"state-{Guid.NewGuid():N}";
        var now = _clock.GetUtcNow().UtcDateTime;
        await using (var seed = Admin(database))
        {
            seed.ExternalAuthStates.Add(new ExternalAuthState
            {
                Id = Guid.NewGuid(),
                Token = HashHelper.Sha256(plainToken),
                Provider = Provider,
                RedirectUri = RedirectUri,
                CreatedAt = now,
                ExpiresAt = now.AddMinutes(10)
            });
            await seed.SaveChangesAsync();
        }

        var provider = Substitute.For<IExternalAuthProvider>();
        provider.Name.Returns(Provider);
        provider.ExchangeCodeAsync(Arg.Any<ProviderCredentials>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<CancellationToken>())
            .Returns(new ExternalUserInfo(ProviderKey, Email, EmailVerified: true, "Jane", "Doe"));
        var providerConfig = Substitute.For<IProviderConfigService>();
        providerConfig.GetCredentialsAsync(Provider, Arg.Any<CancellationToken>())
            .Returns(new ProviderCredentialsOutput("client-id", "client-secret"));

        var service = new ExternalAuthService(
            users,
            _clock,
            Substitute.For<IUserContext>(),
            Substitute.For<IAuditService>(),
            Substitute.For<HybridCache>(),
            _tokens,
            Substitute.For<ICookieService>(),
            Options.Create(new ExternalAuthOptions { AllowedRedirectUris = [RedirectUri] }),
            [provider],
            providerConfig,
            Substitute.For<ILogger<ExternalAuthService>>(),
            db,
            new RoleAuthorityResolver(db));
        return await service.HandleCallbackAsync(new ExternalCallbackInput("code", plainToken), useCookies: false,
            CancellationToken.None);
    }

    private static IOptions<AuthenticationOptions> AuthOptions() => Options.Create(new AuthenticationOptions
    {
        Jwt = new AuthenticationOptions.JwtOptions
        {
            Key = "ThisIsATestSigningKeyThatIsAtLeast64CharactersLongForTestFixtures!",
            Issuer = "test-issuer",
            Audience = "test-audience"
        }
    });

    /// <param name="single">True for one-workspace mode, false for multiple workspaces, null for no installation record.</param>
    /// <param name="status">Lifecycle state of the configured workspace.</param>
    private async Task<PostgresRestrictedRoleDatabase> SeedAsync(bool? single,
        WorkspaceStatus status = WorkspaceStatus.Active)
    {
        var database = await WorkspaceDirectorySchema.CreateDatabaseAsync();
        try
        {
            await using var db = Admin(database);
            db.AddRange(
                new ApplicationRole
                {
                    Id = _userRole,
                    Name = AppRoles.User,
                    NormalizedName = AppRoles.User.ToUpperInvariant(),
                    IsSystem = true,
                    Rank = 100
                },
                new Workspace { Id = _workspace, Name = "Default", Status = status },
                new Workspace { Id = _other, Name = "Other", Status = WorkspaceStatus.Active },
                // A workspace role named like the global default must never be assigned by that name.
                new WorkspaceRole
                {
                    TenantId = _workspace,
                    Id = _support,
                    Name = AppRoles.User,
                    NormalizedName = AppRoles.User.ToUpperInvariant(),
                    Rank = 0
                });
            if (single is { } isSingle)
            {
                db.Add(new WorkspaceInstallation { DefaultWorkspaceId = _workspace, Multiple = !isSingle });
            }
            await db.SaveChangesAsync();
            return database;
        }
        catch
        {
            await database.DisposeAsync();
            throw;
        }
    }

    private static async Task ExecuteAsync(PostgresRestrictedRoleDatabase database, string sql)
    {
        await using var db = Admin(database);
        await db.Database.ExecuteSqlRawAsync(sql);
    }

    private static MyProjectDbContext Admin(PostgresRestrictedRoleDatabase database) =>
        new(new DbContextOptionsBuilder<MyProjectDbContext>().UseNpgsql(database.AdminConnectionString).Options);

    // Retrying like production unless a test opens its own transactions.
    private static MyProjectDbContext Runtime(PostgresRestrictedRoleDatabase database, IInterceptor? commit = null,
        bool retry = true)
    {
        var runtime = database.CreateRuntimeDataSource();
        var options = new DbContextOptionsBuilder<MyProjectDbContext>()
            .UseNpgsql(runtime, npgsql =>
            {
                if (retry)
                {
                    npgsql.EnableRetryOnFailure();
                }
            });
        if (commit is not null)
        {
            options.AddInterceptors(commit);
        }
        return new MyProjectDbContext(options.Options);
    }
}
