using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Cookies;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Application.Features.Email;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Admin.Services;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Audit.Services;
using MyProject.Infrastructure.Features.Authentication.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Features.Email.Options;
using MyProject.Infrastructure.Persistence;
using MyProject.Infrastructure.Telemetry;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Sign-ins that overlap a revocation of all sessions, against a real PostgreSQL database with the real Identity
/// managers, token session service and audit service. No session may outlive the revocation. Each rejection is
/// counted in the sign-in failure metrics with the same reason as its audit event.
/// </summary>
public sealed class SignInRevocationPostgresTests : IDisposable
{
    private const string Email = "owner@example.com";
    private const string Password = "Correct-Password1";
    private const string NewPassword = "Changed-Password1";
    private const string ChallengeToken = "challenge-token";
    private const string ValidCode = "123456";

    private readonly FakeTimeProvider _timeProvider = new(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly ICookieService _cookieService = Substitute.For<ICookieService>();
    private readonly TestMeterFactory _meterFactory = new();
    private readonly MetricCollector<long> _loginFailures;
    private readonly MetricCollector<long> _twoFactorFailures;

    public SignInRevocationPostgresTests()
    {
        _loginFailures = new MetricCollector<long>(_meterFactory, "MyProject", "myproject.auth.login.failures");
        _twoFactorFailures = new MetricCollector<long>(_meterFactory, "MyProject", "myproject.auth.two_factor.failures");
    }

    public void Dispose()
    {
        _loginFailures.Dispose();
        _twoFactorFailures.Dispose();
        _meterFactory.Dispose();
    }

    /// <summary>What makes every session of the user end.</summary>
    public enum Revocation
    {
        PasswordChange,
        AdminLock,

        /// <summary>Too many failed attempts: later sign-ins are blocked, but existing sessions stay.</summary>
        FailedAttemptsLock,

        /// <summary>Logout: the account itself does not change until the security stamp rotates.</summary>
        SessionsOnly
    }

    [PostgresTheory]
    [InlineData(Revocation.PasswordChange)]
    [InlineData(Revocation.AdminLock)]
    [InlineData(Revocation.FailedAttemptsLock)]
    public async Task Login_SessionsRevokedBeforeTokensAreSaved_IsRejected(Revocation revocation)
    {
        await using var database = await CreateDatabaseAsync(twoFactorEnabled: false);
        var revoke = BeforeSaveOf<RefreshToken>(() => RevokeAsync(database, revocation));

        var result = await RunAsync(database, sut => sut.Login(Email, Password, useCookies: true), revoke);

        Assert.True(revoke.Ran);
        Assert.Equal(ErrorMessages.Auth.LoginInvalidCredentials, result.Error);
        _cookieService.DidNotReceiveWithAnyArgs().SetSecureCookie(default!, default!, default);
        await AssertNoLiveSessionAsync(database);
        await AssertAuditedAsync(database, failures: AuditActions.LoginFailure, successes: AuditActions.LoginSuccess);
    }

    [PostgresTheory]
    [InlineData(Revocation.PasswordChange)]
    [InlineData(Revocation.AdminLock)]
    [InlineData(Revocation.FailedAttemptsLock)]
    public async Task TwoFactorLogin_SessionsRevokedBeforeTokensAreSaved_IsRejected(Revocation revocation)
    {
        await using var database = await CreateDatabaseAsync();
        await SeedChallengeAsync(database);
        var revoke = BeforeSaveOf<RefreshToken>(() => RevokeAsync(database, revocation));

        var result = await RunAsync(database,
            sut => sut.CompleteTwoFactorLoginAsync(ChallengeToken, ValidCode, useCookies: true), revoke);

        Assert.True(revoke.Ran);
        Assert.Equal(ErrorMessages.TwoFactor.ChallengeNotFound, result.Error);
        _cookieService.DidNotReceiveWithAnyArgs().SetSecureCookie(default!, default!, default);
        await AssertNoLiveSessionAsync(database);
        await AssertAuditedAsync(database, AuditActions.TwoFactorLoginFailure, AuditActions.TwoFactorLoginSuccess);
    }

    [PostgresFact]
    public async Task RecoveryLogin_SessionsRevokedBeforeTokensAreSaved_IsRejected()
    {
        await using var database = await CreateDatabaseAsync();
        await SeedChallengeAsync(database);
        string recoveryCode;
        await using (var context = database.CreateContext())
        {
            using var userManager = new ScriptedUserManager(context);
            recoveryCode = (await userManager.GenerateNewTwoFactorRecoveryCodesAsync(
                await context.Users.SingleAsync(), 1))!.Single();
        }

        var revoke = BeforeSaveOf<RefreshToken>(() => RevokeAsync(database, Revocation.PasswordChange));

        var result = await RunAsync(database,
            sut => sut.CompleteTwoFactorRecoveryLoginAsync(ChallengeToken, recoveryCode, false), revoke);

        Assert.True(revoke.Ran);
        Assert.Equal(ErrorMessages.TwoFactor.ChallengeNotFound, result.Error);
        await AssertNoLiveSessionAsync(database);
        await AssertAuditedAsync(database, AuditActions.TwoFactorLoginFailure, AuditActions.TwoFactorLoginSuccess);
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SignIn_TokensSavedJustBeforeTheStampRotates_AreRevoked(bool twoFactor)
    {
        await using var database = await CreateDatabaseAsync(twoFactor);
        if (twoFactor)
        {
            await SeedChallengeAsync(database);
        }

        var readyToSave = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokensInvalidated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The sign-in saves its tokens after the first invalidation, just before the stamp rotates
        var signIn = Task.Run(async () =>
        {
            var hold = BeforeSaveOf<RefreshToken>(async () =>
            {
                readyToSave.SetResult();
                await tokensInvalidated.Task.WaitAsync(TimeSpan.FromSeconds(30));
            });
            return twoFactor
                ? (await RunAsync(database,
                    sut => sut.CompleteTwoFactorLoginAsync(ChallengeToken, ValidCode, false), hold)).IsSuccess
                : (await RunAsync(database, sut => sut.Login(Email, Password), hold)).IsSuccess;
        });
        await readyToSave.Task.WaitAsync(TimeSpan.FromSeconds(30));

        var rotation = new RunOnceBeforeSaveInterceptor(IsStampRotation, async () =>
        {
            tokensInvalidated.SetResult();
            await signIn;
        });
        await RevokeAsync(database, Revocation.SessionsOnly, rotation);

        Assert.True(rotation.Ran);
        Assert.True(await signIn);
        await AssertNoLiveSessionAsync(database);
        await using var verify = database.CreateContext();
        var token = Assert.Single(await verify.RefreshTokens.ToListAsync());
        // Only the pass after the rotation can have marked the session the sign-in saved
        var session = await verify.Set<UserSession>().SingleAsync();
        Assert.Equal(token.SessionId, session.Id);
        Assert.Equal(_timeProvider.GetUtcNow().UtcDateTime, session.RevokedAt);
    }

    [PostgresFact]
    public async Task Login_ChallengeSavedJustBeforeTheStampRotates_IsClosed()
    {
        await using var database = await CreateDatabaseAsync();
        var rotation = new RunOnceBeforeSaveInterceptor(IsStampRotation,
            async () => Assert.True((await RunAsync(database, sut => sut.Login(Email, Password))).IsSuccess));

        await RevokeAsync(database, Revocation.SessionsOnly, rotation);

        Assert.True(rotation.Ran);
        await using var verify = database.CreateContext();
        Assert.True((await verify.TwoFactorChallenges.SingleAsync()).IsUsed);
    }

    [PostgresFact]
    public async Task Login_AccountDeletedBeforeTokensAreSaved_IsRejected()
    {
        await using var database = await CreateDatabaseAsync(twoFactorEnabled: false);
        var delete = BeforeSaveOf<RefreshToken>(async () =>
        {
            await using var other = database.CreateContext();
            await other.Users.ExecuteDeleteAsync();
        });

        var result = await RunAsync(database, sut => sut.Login(Email, Password), delete);

        Assert.True(delete.Ran);
        Assert.Equal(ErrorMessages.Auth.LoginInvalidCredentials, result.Error);
    }

    [PostgresTheory]
    [InlineData(Revocation.PasswordChange)]
    [InlineData(Revocation.AdminLock)]
    [InlineData(Revocation.FailedAttemptsLock)]
    public async Task Login_SessionsRevokedBeforeChallengeIsSaved_IssuesNoChallenge(Revocation revocation)
    {
        await using var database = await CreateDatabaseAsync();
        var revoke = BeforeSaveOf<TwoFactorChallenge>(() => RevokeAsync(database, revocation));

        var result = await RunAsync(database, sut => sut.Login(Email, Password), revoke);

        Assert.True(revoke.Ran);
        Assert.Equal(ErrorMessages.Auth.LoginInvalidCredentials, result.Error);
        await AssertNoLiveSessionAsync(database);
        await AssertAuditedAsync(database, AuditActions.LoginFailure, AuditActions.LoginSuccess);
    }

    [PostgresTheory]
    [InlineData(Revocation.PasswordChange)]
    [InlineData(Revocation.AdminLock)]
    public async Task TwoFactorLogin_ChallengeFromBeforeARevocation_IsRejected(Revocation revocation)
    {
        await using var database = await CreateDatabaseAsync();
        await SeedChallengeAsync(database);

        await RevokeAsync(database, revocation);
        var result = await RunAsync(database,
            sut => sut.CompleteTwoFactorLoginAsync(ChallengeToken, ValidCode, false));

        Assert.Equal(ErrorMessages.TwoFactor.ChallengeNotFound, result.Error);
        await AssertNoLiveSessionAsync(database);
        await AssertAuditedAsync(database, AuditActions.TwoFactorLoginFailure, AuditActions.TwoFactorLoginSuccess,
            "challenge_already_used");
    }

    [PostgresFact]
    public async Task TwoFactorLogin_AdminLockAfterCodeVerification_RejectsChallengeClaim()
    {
        await using var database = await CreateDatabaseAsync();
        await SeedChallengeAsync(database);
        var revoke = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<TwoFactorChallenge>()
                .Any(e => e.State == EntityState.Modified && e.Entity.IsUsed),
            () => RevokeAsync(database, Revocation.AdminLock));

        var result = await RunAsync(database,
            sut => sut.CompleteTwoFactorLoginAsync(ChallengeToken, ValidCode, false), revoke);

        Assert.True(revoke.Ran);
        Assert.Equal(ErrorMessages.TwoFactor.ChallengeNotFound, result.Error);
        await AssertNoLiveSessionAsync(database);
        await AssertAuditedAsync(database, AuditActions.TwoFactorLoginFailure, AuditActions.TwoFactorLoginSuccess,
            "challenge_already_used");
    }

    [PostgresFact]
    public async Task TwoFactorLogin_ChallengeClosedWhileTakingAnAttempt_IsRejectedAndAudited()
    {
        await using var database = await CreateDatabaseAsync();
        await SeedChallengeAsync(database);
        var revoke = new RunOnceBeforeSaveInterceptor(
            context => context.ChangeTracker.Entries<TwoFactorChallenge>().Any(e => e.State == EntityState.Modified),
            () => RevokeAsync(database, Revocation.PasswordChange));

        var result = await RunAsync(database,
            sut => sut.CompleteTwoFactorLoginAsync(ChallengeToken, ValidCode, false), revoke);

        Assert.True(revoke.Ran);
        Assert.Equal(ErrorMessages.TwoFactor.ChallengeNotFound, result.Error);
        await AssertAuditedAsync(database, AuditActions.TwoFactorLoginFailure, AuditActions.TwoFactorLoginSuccess,
            "challenge_already_used");
    }

    [PostgresTheory]
    [InlineData(Revocation.PasswordChange, true)]
    [InlineData(Revocation.AdminLock, true)]
    [InlineData(Revocation.SessionsOnly, true)]
    [InlineData(Revocation.FailedAttemptsLock, false)]
    public async Task Revocation_OfAnExistingSession_MarksItsRecordOnlyWhenSessionsEnd(Revocation revocation, bool ends)
    {
        await using var database = await CreateDatabaseAsync(twoFactorEnabled: false);
        Assert.True((await RunAsync(database, sut => sut.Login(Email, Password))).IsSuccess);

        await RevokeAsync(database, revocation);

        await using var verify = database.CreateContext();
        var session = await verify.Set<UserSession>().SingleAsync();
        Assert.Equal(ends ? _timeProvider.GetUtcNow().UtcDateTime : null, session.RevokedAt);
        Assert.Equal(ends, (await verify.RefreshTokens.SingleAsync()).IsInvalidated);
    }

    [PostgresFact]
    public async Task Login_AfterAPasswordChange_SignsInWithTheNewPassword()
    {
        await using var database = await CreateDatabaseAsync(twoFactorEnabled: false);
        await RevokeAsync(database, Revocation.PasswordChange);

        var result = await RunAsync(database, sut => sut.Login(Email, NewPassword));

        Assert.True(result.IsSuccess);
        await using var verify = database.CreateContext();
        Assert.Single(await verify.RefreshTokens.Where(token => !token.IsInvalidated).ToListAsync());
        Assert.Null((await verify.Set<UserSession>().SingleAsync()).RevokedAt);
    }

    private static RunOnceBeforeSaveInterceptor BeforeSaveOf<TEntity>(Func<Task> step) where TEntity : class =>
        new(context => context.ChangeTracker.Entries<TEntity>().Any(entry => entry.State == EntityState.Added), step);

    // Identity marks every property as modified, so compare the values
    private static bool IsStampRotation(DbContext context) => context.ChangeTracker.Entries<ApplicationUser>()
        .Select(entry => entry.Property(user => user.SecurityStamp))
        .Any(stamp => stamp.CurrentValue != stamp.OriginalValue);

    private async Task RevokeAsync(IdentityPostgresDatabase database, Revocation revocation,
        IInterceptor? interceptor = null)
    {
        await using var context = interceptor is null ? database.CreateContext() : database.CreateContext(interceptor);
        using var userManager = new ScriptedUserManager(context);
        var user = await context.Users.SingleAsync();

        if (revocation == Revocation.PasswordChange)
        {
            var result = await CreateService(userManager, context, user.Id)
                .ChangePasswordAsync(new ChangePasswordInput(Password, NewPassword));
            Assert.True(result.IsSuccess);
            return;
        }

        if (revocation == Revocation.AdminLock)
        {
            var caller = new ApplicationUser { UserName = "admin@example.com" };
            context.Users.Add(caller);
            await context.SaveChangesAsync();
            TestRoles.SeedPlatformAssigned(context, caller.Id, AppRoles.Admin, AppPermissions.PlatformUsers.Manage);
            var admin = AdminLockFixture.Create(context, _timeProvider, Substitute.For<ITemplatedEmailSender>(),
                NullLogger<AdminService>.Instance);
            Assert.True((await admin.LockUserAsync(caller.Id, user.Id)).IsSuccess);
            return;
        }

        if (revocation == Revocation.FailedAttemptsLock)
        {
            Assert.True((await userManager.SetLockoutEndDateAsync(user, DateTimeOffset.UtcNow.AddYears(100))).Succeeded);
            return;
        }

        await context.RevokeUserSessionsAsync(user.Id, Substitute.For<HybridCache>(), _timeProvider, NullLogger.Instance);
    }

    private async Task<Result<T>> RunAsync<T>(IdentityPostgresDatabase database,
        Func<AuthenticationService, Task<Result<T>>> request, params IInterceptor[] interceptors)
    {
        await using var context = database.CreateContext(interceptors);
        using var userManager = new ScriptedUserManager(context) { ValidTwoFactorCode = ValidCode };
        return await request(CreateService(userManager, context));
    }

    private static async Task<IdentityPostgresDatabase> CreateDatabaseAsync(bool twoFactorEnabled = true)
    {
        var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var user = new ApplicationUser { UserName = Email, Email = Email, TwoFactorEnabled = twoFactorEnabled };
        Assert.True((await userManager.CreateAsync(user, Password)).Succeeded);
        return database;
    }

    private async Task SeedChallengeAsync(IdentityPostgresDatabase database)
    {
        await using var context = database.CreateContext();
        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        context.TwoFactorChallenges.Add(new TwoFactorChallenge
        {
            Id = Guid.NewGuid(),
            Token = HashHelper.Sha256(ChallengeToken),
            UserId = (await context.Users.SingleAsync()).Id,
            CreatedAt = utcNow,
            ExpiresAt = utcNow.AddMinutes(5)
        });
        await context.SaveChangesAsync();
    }

    private AuthenticationService CreateService(ScriptedUserManager userManager, MyProjectDbContext context,
        Guid? signedInUserId = null)
    {
        var authOptions = Options.Create(new AuthenticationOptions
        {
            Jwt = new AuthenticationOptions.JwtOptions
            {
                Key = "ThisIsATestSigningKeyThatIsAtLeast64CharactersLongForTestFixtures!",
                Issuer = "test-issuer",
                Audience = "test-audience"
            }
        });
        var tokenProvider = Substitute.For<ITokenProvider>();
        tokenProvider.GenerateAccessToken(Arg.Any<ApplicationUser>(), Arg.Any<Guid>(), Arg.Any<AccessTokenWindow>()).Returns("access-token");
        tokenProvider.GenerateRefreshToken().Returns(_ => Guid.NewGuid().ToString());
        var userContext = Substitute.For<IUserContext>();
        userContext.UserId.Returns(signedInUserId);
        var signInManager = new SignInManager<ApplicationUser>(
            userManager, Substitute.For<IHttpContextAccessor>(),
            Substitute.For<IUserClaimsPrincipalFactory<ApplicationUser>>(), Options.Create(userManager.Options),
            NullLogger<SignInManager<ApplicationUser>>.Instance,
            Substitute.For<Microsoft.AspNetCore.Authentication.IAuthenticationSchemeProvider>(),
            Substitute.For<IUserConfirmation<ApplicationUser>>());

        return new AuthenticationService(
            userManager,
            signInManager,
            _timeProvider,
            userContext,
            Substitute.For<ITemplatedEmailSender>(),
            new EmailTokenService(context, _timeProvider, authOptions),
            new AuditService(context, _timeProvider, NullLogger<AuditService>.Instance),
            new TokenSessionService(tokenProvider, _timeProvider, _cookieService, Substitute.For<HybridCache>(),
                authOptions, context, NullLogger<TokenSessionService>.Instance, new AuthenticationMetrics(_meterFactory)),
            authOptions,
            Options.Create(new EmailOptions { FrontendBaseUrl = "https://test.example.com" }),
            Substitute.For<ILogger<AuthenticationService>>(),
            context,
            new AuthenticationMetrics(_meterFactory));
    }

    private static async Task AssertNoLiveSessionAsync(IdentityPostgresDatabase database)
    {
        await using var verify = database.CreateContext();
        Assert.Empty(await verify.RefreshTokens.Where(token => !token.IsInvalidated).ToListAsync());
        Assert.Empty(await verify.TwoFactorChallenges.Where(challenge => !challenge.IsUsed).ToListAsync());
        // A session the sign-in saved is either removed with its rejected token or marked by the revocation
        Assert.Empty(await verify.Set<UserSession>().Where(session => session.RevokedAt == null).ToListAsync());
    }

    private async Task AssertAuditedAsync(IdentityPostgresDatabase database, string failures, string successes,
        string reason = "account_changed")
    {
        await using var verify = database.CreateContext();
        var failure = await verify.AuditEvents.SingleAsync(auditEvent => auditEvent.Action == failures);
        Assert.Contains(reason, failure.Metadata);
        Assert.Equal(0, await verify.AuditEvents.CountAsync(auditEvent => auditEvent.Action == successes));

        // The one rejection is counted once, on the instrument of its sign-in step, with the audited reason
        var (counted, other) = failures == AuditActions.LoginFailure
            ? (_loginFailures, _twoFactorFailures)
            : (_twoFactorFailures, _loginFailures);
        var measurement = Assert.Single(counted.GetMeasurementSnapshot());
        Assert.Equal(reason, measurement.Tags["reason"]);
        Assert.Empty(other.GetMeasurementSnapshot());
    }
}
