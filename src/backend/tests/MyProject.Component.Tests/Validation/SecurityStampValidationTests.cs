using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Cryptography;
using MyProject.Infrastructure.Features.Authentication.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Component.Tests.Validation;

public sealed class SecurityStampValidationTests
{
    private static readonly Guid SessionId = Guid.NewGuid();
    private const string StampClaimType = "security_stamp";

    [Theory]
    [InlineData("current", "current", true)]
    [InlineData("rotated", "previous", false)]
    [InlineData("current", null, false)]
    [InlineData(null, "previous", false)]
    [InlineData("", "", false)]
    public async Task OnlyTheCurrentNonemptyStampAuthenticates(string? stored, string? token, bool allowed)
    {
        await using var services = CreateReplica(() => TestDbContextFactory.Create());
        await using var scope = services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MyProjectDbContext>();
        var user = new ApplicationUser { Id = Guid.NewGuid(), SecurityStamp = stored };
        db.AddRange(user, Session(user.Id));
        await db.SaveChangesAsync();

        Assert.Equal(allowed, await ValidateAsync(scope.ServiceProvider, user.Id.ToString(), token));
    }

    [Theory]
    [InlineData("not-a-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public async Task InvalidUserIdFailsAuthentication(string id)
    {
        await using var services = CreateReplica(() => throw new InvalidOperationException("Unexpected lookup."));
        await using var scope = services.CreateAsyncScope();
        Assert.False(await ValidateAsync(scope.ServiceProvider, id, "any"));
    }

    [Fact]
    public async Task UnknownUserFailsAuthentication()
    {
        await using var services = CreateReplica(() => TestDbContextFactory.Create());
        await using var scope = services.CreateAsyncScope();
        Assert.False(await ValidateAsync(scope.ServiceProvider, Guid.NewGuid().ToString(), "any"));
    }

    [PostgresFact]
    public async Task WarmReplicas_ObserveCommittedRotationAndDeletionWithoutInvalidation()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var first = CreateReplica(() => database.CreateContext());
        await using var second = CreateReplica(() => database.CreateContext());
        await using var writer = database.CreateContext();
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = "member", SecurityStamp = "original" };
        writer.AddRange(user, Session(user.Id));
        await writer.SaveChangesAsync();

        var id = user.Id.ToString();
        await CheckBothAsync("original", true);
        user.SecurityStamp = "rotated";
        await writer.SaveChangesAsync();
        await CheckBothAsync("original", false);
        await CheckBothAsync("rotated", true);
        writer.Users.Remove(user);
        await writer.SaveChangesAsync();
        await CheckBothAsync("rotated", false);

        async Task CheckBothAsync(string stamp, bool expected)
        {
            foreach (var replica in new[] { first, second })
            {
                await using var request = replica.CreateAsyncScope();
                Assert.Equal(expected, await ValidateAsync(request.ServiceProvider, id, stamp));
            }
        }
    }

    [PostgresFact]
    public async Task RolledBackRotationNeverAuthenticatesTheUncommittedStamp()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var replica = CreateReplica(() => database.CreateContext());
        await using var writer = database.CreateContext();
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = "member", SecurityStamp = "original" };
        writer.AddRange(user, Session(user.Id));
        await writer.SaveChangesAsync();

        var id = user.Id.ToString();
        await writer.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await writer.Database.BeginTransactionAsync();
            await writer.Users.Where(u => u.Id == user.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, "pending"));

            await using var during = replica.CreateAsyncScope();
            Assert.False(await ValidateAsync(during.ServiceProvider, id, "pending"));
            Assert.True(await ValidateAsync(during.ServiceProvider, id, "original"));
            await transaction.RollbackAsync();
        });

        await using var after = replica.CreateAsyncScope();
        Assert.False(await ValidateAsync(after.ServiceProvider, id, "pending"));
        Assert.True(await ValidateAsync(after.ServiceProvider, id, "original"));
    }

    [PostgresFact]
    public async Task ATrackedAccountCannotHideACommittedRotation()
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        await using var services = CreateReplica(() => database.CreateContext());
        await using var request = services.CreateAsyncScope();
        var db = request.ServiceProvider.GetRequiredService<MyProjectDbContext>();
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = "member", SecurityStamp = "original" };
        db.AddRange(user, Session(user.Id));
        await db.SaveChangesAsync();

        await using var writer = database.CreateContext();
        await writer.Users.Where(u => u.Id == user.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, "rotated"));

        Assert.False(await ValidateAsync(request.ServiceProvider, user.Id.ToString(), "original"));
        Assert.True(await ValidateAsync(request.ServiceProvider, user.Id.ToString(), "rotated"));
    }

    private static UserSession Session(Guid accountId) => new()
    {
        Id = SessionId,
        UserId = accountId,
        CreatedAt = TimeProvider.System.GetUtcNow().UtcDateTime.AddMinutes(-1),
        ExpiresAt = TimeProvider.System.GetUtcNow().UtcDateTime.AddDays(1),
        IsPersistent = false
    };

    private static ServiceProvider CreateReplica(Func<MyProjectDbContext> contextFactory)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // Each replica has a real independent cache to catch a regression to cached validation.
        services.AddHybridCache();
        services.AddScoped(_ => contextFactory());
        services.AddSingleton(TimeProvider.System);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private static async Task<bool> ValidateAsync(IServiceProvider services, string id, string? stamp)
    {
        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, id)], "test");
        identity.AddClaim(new Claim("sid", SessionId.ToString()));
        if (stamp is not null)
        {
            identity.AddClaim(new Claim(StampClaimType, HashHelper.Sha256(stamp)));
        }

        var scheme = new AuthenticationScheme(JwtBearerDefaults.AuthenticationScheme, null, typeof(JwtBearerHandler));
        var context = new TokenValidatedContext(new DefaultHttpContext { RequestServices = services },
            scheme, new JwtBearerOptions())
        {
            Principal = new ClaimsPrincipal(identity)
        };

        await ServiceCollectionExtensions.ValidateSessionAsync<MyProjectDbContext>(context, StampClaimType);
        return context.Result is null;
    }
}
