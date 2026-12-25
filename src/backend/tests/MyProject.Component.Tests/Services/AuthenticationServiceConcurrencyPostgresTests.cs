using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Application.Features.Email;
using MyProject.Application.Features.Email.Models;
using MyProject.Application.Identity;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Audit.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Features.Email.Options;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Parallel sign-in attempts against a real PostgreSQL database, with the real Identity managers and audit service.
/// Every request has its own context, and all of them read the same state before any saves.
/// </summary>
public class AuthenticationServiceConcurrencyPostgresTests
{
    private const string Email = "owner@example.com";
    private const string Password = "Correct-Password1";
    private const string ChallengeToken = "challenge-token";
    private const string ValidCode = "123456";
    private const int MaxAttempts = 5;

    private readonly FakeTimeProvider _timeProvider = new(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
    private readonly ITemplatedEmailSender _emailSender = Substitute.For<ITemplatedEmailSender>();
    private readonly ITokenSessionService _tokenSessionService = Substitute.For<ITokenSessionService>();

    public AuthenticationServiceConcurrencyPostgresTests() =>
        _tokenSessionService.GenerateTokensAsync(Arg.Any<ApplicationUser>(), Arg.Any<bool>(), Arg.Any<bool>(),
            Arg.Any<CancellationToken>()).Returns(new AuthenticationOutput("access-token", "refresh-token"));

    [PostgresFact]
    public async Task TwoFactorLogin_ParallelWrongCodes_ChecksNoMoreThanTheLimit()
    {
        const int requests = MaxAttempts + 3;
        await using var database = await CreateDatabaseAsync();

        var outcomes = await RunInParallelAsync(database, "TwoFactorChallenges", requests,
            (sut, _) => sut.CompleteTwoFactorLoginAsync(ChallengeToken, "000000", false));

        Assert.Equal(MaxAttempts, outcomes.Sum(outcome => outcome.CheckedCodes));
        Assert.Equal(MaxAttempts, outcomes.Count(o => o.Result.Error == ErrorMessages.TwoFactor.InvalidCode));
        Assert.Equal(requests - MaxAttempts,
            outcomes.Count(o => o.Result.Error == ErrorMessages.TwoFactor.ChallengeLocked));
        await using var verify = database.CreateContext();
        Assert.Equal(MaxAttempts, (await verify.TwoFactorChallenges.SingleAsync()).FailedAttempts);
        await AssertAuditCountAsync(database, AuditActions.TwoFactorLoginFailure, requests);
    }

    [PostgresFact]
    public async Task TwoFactorLogin_ParallelValidCodes_SignsInOnce()
    {
        const int requests = 3;
        await using var database = await CreateDatabaseAsync();
        var waiting = 0;
        var allTookAnAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // Hold every request at the code check, so all of them have an accepted code when the first signs in
        var outcomes = await RunInParallelAsync(database, "TwoFactorChallenges", requests,
            (sut, _) => sut.CompleteTwoFactorLoginAsync(ChallengeToken, ValidCode, false),
            beforeTwoFactorCheck: () =>
            {
                if (Interlocked.Increment(ref waiting) == requests)
                {
                    allTookAnAttempt.SetResult();
                }

                return allTookAnAttempt.Task.WaitAsync(TimeSpan.FromSeconds(30));
            });

        Assert.Single(outcomes, outcome => outcome.Result.IsSuccess);
        Assert.Equal(2, outcomes.Count(o => o.Result.Error == ErrorMessages.TwoFactor.ChallengeNotFound));
        await _tokenSessionService.Received(1).GenerateTokensAsync(Arg.Any<ApplicationUser>(), Arg.Any<bool>(),
            Arg.Any<bool>(), Arg.Any<CancellationToken>());
        await AssertAuditCountAsync(database, AuditActions.TwoFactorLoginSuccess, 1);
        await AssertAuditCountAsync(database, AuditActions.TwoFactorLoginFailure, 2);
    }

    [PostgresFact]
    public async Task TwoFactorLogin_ValidCodeRacesWrongCodes_StillSignsIn()
    {
        await using var database = await CreateDatabaseAsync();

        var outcomes = await RunInParallelAsync(database, "TwoFactorChallenges", MaxAttempts,
            (sut, index) => sut.CompleteTwoFactorLoginAsync(ChallengeToken, index == 0 ? ValidCode : "000000", false));

        Assert.True(outcomes[0].Result.IsSuccess);
    }

    [PostgresFact]
    public async Task RecoveryLogin_ParallelUseOfOneCode_SignsInOnceAndAuditsTheRejectedUse()
    {
        await using var database = await CreateDatabaseAsync();
        string recoveryCode;
        await using (var context = database.CreateContext())
        {
            using var userManager = new ScriptedUserManager(context);
            var user = await context.Users.SingleAsync();
            recoveryCode = (await userManager.GenerateNewTwoFactorRecoveryCodesAsync(user, 2))!.First();
        }

        var outcomes = await RunInParallelAsync(database, "UserTokens", 2,
            (sut, _) => sut.CompleteTwoFactorRecoveryLoginAsync(ChallengeToken, recoveryCode, false));

        Assert.Single(outcomes, outcome => outcome.Result.IsSuccess);
        Assert.Single(outcomes, o => o.Result.Error == ErrorMessages.TwoFactor.RecoveryCodeInvalid);
        await AssertAuditCountAsync(database, AuditActions.TwoFactorRecoveryCodeUsed, 1);
        await AssertAuditCountAsync(database, AuditActions.TwoFactorLoginFailure, 1);
    }

    [PostgresFact]
    public async Task Login_ParallelWrongPasswords_CountsAndAuditsEveryAttempt()
    {
        const int requests = MaxAttempts - 1;
        await using var database = await CreateDatabaseAsync();

        var outcomes = await RunInParallelAsync(database, "Users", requests,
            (sut, _) => sut.Login(Email, "Wrong-Password1"));

        Assert.All(outcomes, o => Assert.Equal(ErrorMessages.Auth.LoginInvalidCredentials, o.Result.Error));
        await using var verify = database.CreateContext();
        Assert.Equal(requests, (await verify.Users.SingleAsync()).AccessFailedCount);
        await AssertAuditCountAsync(database, AuditActions.LoginFailure, requests);
    }

    [PostgresFact]
    public async Task Login_ParallelWrongPasswordsPastTheLimit_LocksOnceAndEmailsOnce()
    {
        const int requests = MaxAttempts + 3;
        await using var database = await CreateDatabaseAsync();

        await RunInParallelAsync(database, "Users", requests, (sut, _) => sut.Login(Email, "Wrong-Password1"));

        await using var verify = database.CreateContext();
        var user = await verify.Users.SingleAsync();
        Assert.True(user.LockoutEnd > DateTimeOffset.UtcNow);
        Assert.Equal(0, user.AccessFailedCount);
        await AssertAuditCountAsync(database, AuditActions.LoginFailure, requests);
        var metadata = await verify.AuditEvents.Select(auditEvent => auditEvent.Metadata).ToListAsync();
        Assert.Single(metadata, value => value is not null && value.Contains("lockout_triggered"));
        await _emailSender.Received(1).SendSafeAsync(EmailTemplateNames.AccountLocked, Arg.Any<AccountLockedModel>(),
            Email, Arg.Any<CancellationToken>());
    }

    [PostgresFact]
    public async Task Login_ParallelCorrectPasswordsAfterAFailure_NeverCountsThemAsFailures()
    {
        await using var database = await CreateDatabaseAsync(twoFactorEnabled: false, accessFailedCount: 1);

        var outcomes = await RunInParallelAsync(database, "Users", 3, (sut, _) => sut.Login(Email, Password));

        // Identity rejects a correct password whose count reset lost the race
        Assert.Single(outcomes, outcome => outcome.Result.IsSuccess);
        await using var verify = database.CreateContext();
        Assert.Equal(0, (await verify.Users.SingleAsync()).AccessFailedCount);
        await AssertAuditCountAsync(database, AuditActions.LoginFailure, 2);
        await AssertAuditCountAsync(database, AuditActions.LoginSuccess, 1);
    }

    [PostgresFact]
    public async Task Login_ParallelRehashOfAnOldPasswordHash_SignsInAndAuditsEveryRequest()
    {
        await using var database = await CreateDatabaseAsync(twoFactorEnabled: false);
        await StoreOldPasswordHashAsync(database);

        var outcomes = await RunInParallelAsync(database, "Users", 3, (sut, _) => sut.Login(Email, Password));

        Assert.All(outcomes, outcome => Assert.True(outcome.Result.IsSuccess));
        await AssertAuditCountAsync(database, AuditActions.LoginSuccess, 3);
    }

    [PostgresFact]
    public Task Login_PasswordChangedDuringRehash_IsRejected() =>
        AssertRehashLosesToAsync(users => users.ExecuteUpdateAsync(user => user
            .SetProperty(u => u.PasswordHash, new PasswordHasher<ApplicationUser>()
                .HashPassword(new ApplicationUser(), "New-Password1"))));

    [PostgresFact]
    public Task Login_AccountLockedDuringRehash_IsRejected() =>
        AssertRehashLosesToAsync(users => users.ExecuteUpdateAsync(user => user
            .SetProperty(u => u.LockoutEnd, DateTimeOffset.UtcNow.AddHours(1))));

    [PostgresFact]
    public Task Login_AccountDeletedDuringRehash_IsRejected() =>
        AssertRehashLosesToAsync(users => users.ExecuteDeleteAsync());

    private async Task AssertRehashLosesToAsync(Func<IQueryable<ApplicationUser>, Task> concurrentChange)
    {
        await using var database = await CreateDatabaseAsync(twoFactorEnabled: false);
        await StoreOldPasswordHashAsync(database);
        var conflict = new ConcurrentUserWriteInterceptor();
        conflict.ConflictOnNextSaves(async userId =>
        {
            await using var other = database.CreateContext();
            await concurrentChange(other.Users.Where(user => user.Id == userId));
        });

        var outcomes = await RunInParallelAsync(database, "Users", 1, (sut, _) => sut.Login(Email, Password),
            interceptor: conflict);

        Assert.Equal(1, conflict.Conflicts);
        Assert.Equal(ErrorMessages.Auth.LoginInvalidCredentials, outcomes[0].Result.Error);
        await _tokenSessionService.DidNotReceiveWithAnyArgs().GenerateTokensAsync(default!, default, default, default);
        await AssertAuditCountAsync(database, AuditActions.LoginFailure, 1);
    }

    /// <summary>Stores a hash of the password that Identity upgrades on the next sign-in.</summary>
    private static async Task StoreOldPasswordHashAsync(IdentityPostgresDatabase database)
    {
        var oldHash = new PasswordHasher<ApplicationUser>(Options.Create(new PasswordHasherOptions { IterationCount = 1000 }))
            .HashPassword(new ApplicationUser(), Password);
        await using var context = database.CreateContext();
        await context.Users.ExecuteUpdateAsync(user => user.SetProperty(u => u.PasswordHash, oldHash));
    }

    [PostgresFact]
    public async Task Login_UserNoLongerPassesValidation_CountsWrongPasswordsAndLetsTheOwnerBackIn()
    {
        const string invalidUserName = "own er@example.com";
        await using var database = await CreateDatabaseAsync(twoFactorEnabled: false);
        await using (var context = database.CreateContext())
        {
            await context.Users.ExecuteUpdateAsync(user => user
                .SetProperty(u => u.UserName, invalidUserName)
                .SetProperty(u => u.NormalizedUserName, invalidUserName.ToUpperInvariant()));
        }

        await RunInParallelAsync(database, "Users", 1, (sut, _) => sut.Login(invalidUserName, "Wrong-Password1"));

        await using (var verify = database.CreateContext())
        {
            Assert.Equal(1, (await verify.Users.SingleAsync()).AccessFailedCount);
        }

        // Identity answers the first correct password with a failure because it refuses to save the count reset,
        // which is then saved with the audit event
        await RunInParallelAsync(database, "Users", 1, (sut, _) => sut.Login(invalidUserName, Password));
        var second = await RunInParallelAsync(database, "Users", 1, (sut, _) => sut.Login(invalidUserName, Password));

        Assert.True(second[0].Result.IsSuccess);
        await AssertAuditCountAsync(database, AuditActions.LoginFailure, 2);
    }

    private async Task<IdentityPostgresDatabase> CreateDatabaseAsync(bool twoFactorEnabled = true,
        int accessFailedCount = 0)
    {
        var database = await IdentityPostgresDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var user = new ApplicationUser
        {
            UserName = Email,
            Email = Email,
            TwoFactorEnabled = twoFactorEnabled,
            AccessFailedCount = accessFailedCount
        };
        Assert.True((await userManager.CreateAsync(user, Password)).Succeeded);

        var utcNow = _timeProvider.GetUtcNow().UtcDateTime;
        context.TwoFactorChallenges.Add(new TwoFactorChallenge
        {
            Id = Guid.NewGuid(),
            Token = HashHelper.Sha256(ChallengeToken),
            UserId = user.Id,
            CreatedAt = utcNow,
            ExpiresAt = utcNow.AddMinutes(5)
        });
        await context.SaveChangesAsync();
        return database;
    }

    /// <summary>Runs the requests in parallel, each on its own context, all starting from the same stored state.</summary>
    private async Task<(Result<T> Result, int CheckedCodes)[]> RunInParallelAsync<T>(IdentityPostgresDatabase database,
        string racedTable, int requests, Func<AuthenticationService, int, Task<Result<T>>> request,
        Func<Task>? beforeTwoFactorCheck = null, IInterceptor? interceptor = null)
    {
        var race = new SimultaneousReadInterceptor(racedTable, requests);
        var outcomes = await Task.WhenAll(Enumerable.Range(0, requests).Select(async index =>
        {
            await using var context = database.CreateContext(interceptor is null ? [race] : [race, interceptor]);
            using var userManager = new ScriptedUserManager(context)
            {
                ValidTwoFactorCode = ValidCode,
                BeforeTwoFactorCheck = beforeTwoFactorCheck
            };
            var result = await request(CreateService(userManager, context), index);
            return (result, userManager.CheckedTwoFactorCodes);
        }));
        race.AssertRaced();
        return outcomes;
    }

    private AuthenticationService CreateService(ScriptedUserManager userManager, MyProjectDbContext context)
    {
        var authOptions = Options.Create(new AuthenticationOptions
        {
            Jwt = new AuthenticationOptions.JwtOptions
            {
                Key = "ThisIsATestSigningKeyThatIsAtLeast64CharactersLongForTestFixtures!",
                Issuer = "test-issuer",
                Audience = "test-audience"
            },
            TwoFactor = new AuthenticationOptions.TwoFactorOptions { MaxChallengeAttempts = MaxAttempts }
        });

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
            Substitute.For<IUserContext>(),
            _emailSender,
            new EmailTokenService(context, _timeProvider, authOptions),
            new AuditService(context, _timeProvider, NullLogger<AuditService>.Instance),
            _tokenSessionService,
            authOptions,
            Options.Create(new EmailOptions { FrontendBaseUrl = "https://test.example.com" }),
            Substitute.For<ILogger<AuthenticationService>>(),
            context);
    }

    private static async Task AssertAuditCountAsync(IdentityPostgresDatabase database, string action, int count)
    {
        await using var verify = database.CreateContext();
        Assert.Equal(count, await verify.AuditEvents.CountAsync(auditEvent => auditEvent.Action == action));
    }
}
