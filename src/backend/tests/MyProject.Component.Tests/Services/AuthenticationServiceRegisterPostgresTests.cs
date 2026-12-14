using System.Data.Common;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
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
using MyProject.Application.Identity.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Options;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Features.Email.Options;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;
using Npgsql;

namespace MyProject.Component.Tests.Services;

/// <summary>
/// Registration against a real PostgreSQL database with a real Identity <see cref="UserManager{TUser}"/> and the
/// retrying execution strategy production uses. The InMemory provider ignores transactions, so only a relational
/// database can show that a failed role step leaves no user behind. Each test creates its own database next to
/// the one <see cref="PostgresFactAttribute.ConnectionString"/> names and drops it afterwards, so the connection's
/// role needs the CREATEDB privilege.
/// </summary>
public class AuthenticationServiceRegisterPostgresTests
{
    private const string Email = "register-rollback@example.com";
    private const string Password = "Password1";

    private readonly ITemplatedEmailSender _templatedEmailSender = Substitute.For<ITemplatedEmailSender>();
    private readonly IAuditService _auditService = Substitute.For<IAuditService>();

    [PostgresFact]
    public async Task Register_RoleAssignFails_RollsBackUserAndAllowsRegisteringAgain()
    {
        await using var database = await RegisterDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        // Fail after Identity saved the role row, so the rollback must remove both rows
        userManager.AfterAddToRole = () => Task.FromResult(IdentityResult.Failed(new IdentityError { Code = "RoleError" }));

        var failed = await sut.Register(CreateInput());

        Assert.Equal(ErrorMessages.Auth.RegisterRoleAssignFailed, failed.Error);
        await AssertNoRegistrationAsync(database);

        userManager.AfterAddToRole = null;

        var retried = await sut.Register(CreateInput());

        Assert.True(retried.IsSuccess);
        await AssertSingleRegistrationAsync(database, retried.Value);
    }

    [PostgresFact]
    public async Task Register_RoleAssignThrows_RollsBackUserAndAllowsRegisteringAgain()
    {
        await using var database = await RegisterDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        userManager.AfterAddToRole = () => throw new InvalidOperationException("simulated role failure");

        await Assert.ThrowsAsync<InvalidOperationException>(() => sut.Register(CreateInput()));
        await AssertNoRegistrationAsync(database);

        userManager.AfterAddToRole = null;

        var retried = await sut.Register(CreateInput());

        Assert.True(retried.IsSuccess);
        await AssertSingleRegistrationAsync(database, retried.Value);
    }

    [PostgresFact]
    public async Task Register_TransientFailureBeforeCommit_RetriesWithANewUser()
    {
        await using var database = await RegisterDatabase.CreateAsync();
        await using var context = database.CreateContext();
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        var attempts = 0;
        userManager.AfterAddToRole = () => ++attempts == 1
            ? throw CreateTransientException()
            : Task.FromResult(IdentityResult.Success);

        var result = await sut.Register(CreateInput());

        Assert.True(result.IsSuccess);
        Assert.Equal(2, attempts);
        await AssertSingleRegistrationAsync(database, result.Value);
    }

    [PostgresFact]
    public async Task Register_CommitSucceedsButReportsTransientFailure_CompletesOnce()
    {
        var commitFailure = new FailFirstCommitAfterSuccessInterceptor();
        await using var database = await RegisterDatabase.CreateAsync();
        await using var context = database.CreateContext(commitFailure);
        using var userManager = new ScriptedUserManager(context);
        var sut = CreateService(userManager, context);

        var result = await sut.Register(CreateInput());

        Assert.True(commitFailure.Fired);
        Assert.True(result.IsSuccess);
        await AssertSingleRegistrationAsync(database, result.Value);
    }

    private static RegisterInput CreateInput() => new(Email, Password, "Jane", "Doe", null);

    /// <summary>A connection failure the Npgsql execution strategy treats as transient and retries.</summary>
    private static NpgsqlException CreateTransientException() =>
        new("simulated connection drop", new TimeoutException());

    private AuthenticationService CreateService(UserManager<ApplicationUser> userManager, MyProjectDbContext context)
    {
        var timeProvider = new FakeTimeProvider(new DateTimeOffset(2025, 1, 15, 12, 0, 0, TimeSpan.Zero));
        var authOptions = Options.Create(new AuthenticationOptions
        {
            Jwt = new AuthenticationOptions.JwtOptions
            {
                Key = "ThisIsATestSigningKeyThatIsAtLeast64CharactersLongForTestFixtures!",
                Issuer = "test-issuer",
                Audience = "test-audience"
            }
        });
        var emailOptions = Options.Create(new EmailOptions
        {
            FromAddress = "noreply@test.com",
            FromName = "Test",
            FrontendBaseUrl = "https://test.example.com"
        });

        return new AuthenticationService(
            userManager,
            IdentityMockHelpers.CreateMockSignInManager(userManager),
            timeProvider,
            Substitute.For<IUserContext>(),
            _templatedEmailSender,
            new EmailTokenService(context, timeProvider, authOptions),
            _auditService,
            Substitute.For<ITokenSessionService>(),
            authOptions,
            emailOptions,
            Substitute.For<ILogger<AuthenticationService>>(),
            context);
    }

    /// <summary>Asserts on a fresh context that no user, role assignment or email token was left behind.</summary>
    private async Task AssertNoRegistrationAsync(RegisterDatabase database)
    {
        await using var verify = database.CreateContext();
        Assert.Empty(await verify.Users.ToListAsync());
        Assert.Empty(await verify.UserRoles.ToListAsync());
        Assert.Empty(await verify.EmailTokens.ToListAsync());
        await _templatedEmailSender.DidNotReceive().SendSafeAsync(
            Arg.Any<string>(), Arg.Any<VerifyEmailModel>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
        await AssertRegisterAuditCountAsync(0);
    }

    /// <summary>
    /// Asserts on a fresh context that exactly one user exists, holds the default role, and got exactly one
    /// verification email and one Register audit entry.
    /// </summary>
    private async Task AssertSingleRegistrationAsync(RegisterDatabase database, Guid userId)
    {
        await using var verify = database.CreateContext();
        var user = Assert.Single(await verify.Users.ToListAsync());
        Assert.Equal(userId, user.Id);
        var userRole = Assert.Single(await verify.UserRoles.ToListAsync());
        Assert.Equal(userId, userRole.UserId);
        Assert.Equal(database.UserRoleId, userRole.RoleId);
        Assert.Single(await verify.EmailTokens.ToListAsync());
        await _templatedEmailSender.Received(1).SendSafeAsync(
            Arg.Any<string>(), Arg.Any<VerifyEmailModel>(), Email, Arg.Any<CancellationToken>());
        await AssertRegisterAuditCountAsync(1);
    }

    private async Task AssertRegisterAuditCountAsync(int count) =>
        await _auditService.Received(count).LogAsync(
            AuditActions.Register,
            userId: Arg.Any<Guid?>(),
            targetEntityType: Arg.Any<string?>(),
            targetEntityId: Arg.Any<Guid?>(),
            metadata: Arg.Any<string?>(),
            ct: Arg.Any<CancellationToken>());

    /// <summary>
    /// A real Identity <see cref="UserManager{TUser}"/> over the test context with the production user and
    /// password rules, whose role step can be made to fail or throw after Identity saved the assignment.
    /// </summary>
    private sealed class ScriptedUserManager(MyProjectDbContext context) : UserManager<ApplicationUser>(
        new UserStore<ApplicationUser, ApplicationRole, MyProjectDbContext, Guid>(context),
        Microsoft.Extensions.Options.Options.Create(new IdentityOptions
        {
            User = { RequireUniqueEmail = true },
            Password = { RequireNonAlphanumeric = false, RequiredLength = 6 }
        }),
        new PasswordHasher<ApplicationUser>(),
        [new UserValidator<ApplicationUser>()],
        [new PasswordValidator<ApplicationUser>()],
        new UpperInvariantLookupNormalizer(),
        new IdentityErrorDescriber(),
        Substitute.For<IServiceProvider>(),
        NullLogger<UserManager<ApplicationUser>>.Instance)
    {
        /// <summary>When set, runs after the real role assignment and replaces its result.</summary>
        public Func<Task<IdentityResult>>? AfterAddToRole { get; set; }

        /// <inheritdoc />
        public override async Task<IdentityResult> AddToRoleAsync(ApplicationUser user, string role)
        {
            var result = await base.AddToRoleAsync(user, role);
            return AfterAddToRole is { } afterAddToRole ? await afterAddToRole() : result;
        }

        /// <summary>No token provider is registered here; the token's content does not matter to these tests.</summary>
        public override Task<string> GenerateEmailConfirmationTokenAsync(ApplicationUser user) =>
            Task.FromResult("confirm-token");
    }

    /// <summary>
    /// Lets the first commit reach the database, then reports a transient connection failure, the way a
    /// connection that drops before the commit acknowledgement arrives does.
    /// </summary>
    private sealed class FailFirstCommitAfterSuccessInterceptor : DbTransactionInterceptor
    {
        /// <summary>Gets whether the simulated failure was raised.</summary>
        public bool Fired { get; private set; }

        /// <inheritdoc />
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            if (Fired)
            {
                return Task.CompletedTask;
            }

            Fired = true;
            throw CreateTransientException();
        }
    }

    /// <summary>
    /// A throwaway database with the application schema and the default User role, dropped on dispose.
    /// </summary>
    private sealed class RegisterDatabase : IAsyncDisposable
    {
        private readonly string _connectionString;

        private RegisterDatabase(string connectionString, Guid userRoleId)
        {
            _connectionString = connectionString;
            UserRoleId = userRoleId;
        }

        /// <summary>The id of the seeded default role.</summary>
        public Guid UserRoleId { get; }

        public static async Task<RegisterDatabase> CreateAsync()
        {
            var builder = new NpgsqlConnectionStringBuilder(PostgresFactAttribute.ConnectionString)
            {
                Database = $"register_rollback_{Guid.NewGuid():N}"
            };
            var userRoleId = Guid.NewGuid();
            var database = new RegisterDatabase(builder.ConnectionString, userRoleId);

            await using var context = database.CreateContext();
            await context.Database.EnsureCreatedAsync();
            context.Roles.Add(new ApplicationRole
            {
                Id = userRoleId,
                Name = AppRoles.User,
                NormalizedName = AppRoles.User.ToUpperInvariant(),
                IsSystem = true,
                Rank = 100
            });
            await context.SaveChangesAsync();

            return database;
        }

        /// <summary>Creates a context with the production retrying execution strategy.</summary>
        public MyProjectDbContext CreateContext(params IInterceptor[] interceptors) =>
            new(new DbContextOptionsBuilder<MyProjectDbContext>()
                .UseNpgsql(_connectionString, npgsqlOptions => npgsqlOptions.EnableRetryOnFailure())
                .AddInterceptors(interceptors)
                .Options);

        public async ValueTask DisposeAsync()
        {
            await using var context = CreateContext();
            await context.Database.EnsureDeletedAsync();
        }
    }
}
