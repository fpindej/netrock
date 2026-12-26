using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using MyProject.Application.Cookies;
using MyProject.Application.Cookies.Constants;
using MyProject.Component.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;

namespace MyProject.Component.Tests.Services;

public class SessionBindingPostgresTests
{
    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RotationAndGraceSibling_PreserveSessionBindingAndIssueDistinctTokens(bool legacy)
    {
        await using var database = await IdentityPostgresDatabase.CreateAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Authentication:Jwt:Key"] = "ThisIsATestSigningKeyThatIsAtLeast64CharactersLongForTestFixtures!",
            ["Authentication:Jwt:Issuer"] = "test-issuer",
            ["Authentication:Jwt:Audience"] = "test-audience"
        }).Build();

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(TimeProvider.System);
        services.AddLogging();
        services.AddHybridCache();
        services.AddScoped(_ => database.CreateContext());
        services.AddScoped(_ => Substitute.For<ICookieService>());
        services.AddScoped<IRoleAuthorityResolver, RoleAuthorityResolver>();
        services.AddIdentity<MyProjectDbContext>(config);
        await using var container = services.BuildServiceProvider(validateScopes: true);
        await using var scope = container.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MyProjectDbContext>();
        var user = new ApplicationUser { Id = Guid.NewGuid(), UserName = "member", SecurityStamp = "original" };
        db.Users.Add(user);
        await db.SaveChangesAsync();

        var sessions = scope.ServiceProvider.GetRequiredService<ITokenSessionService>();
        var signIn = await sessions.GenerateTokensAsync(user, useCookies: false, rememberMe: false);
        Assert.NotNull(signIn);
        var sessionId = await db.RefreshTokens.Select(t => t.SessionId).SingleAsync();
        Assert.NotNull(sessionId);
        Assert.NotEqual(Guid.Empty, sessionId.Value);
        var tokenIds = new HashSet<Guid>();
        await AuthenticateAsync(signIn.AccessToken, cookie: false);

        if (legacy)
        {
            // Simulate a pre-upgrade family before either refresh request reads the row.
            await db.RefreshTokens.ExecuteUpdateAsync(s => s.SetProperty(t => t.SessionId, (Guid?)null));
            sessionId = null;
        }

        for (var i = 0; i < 2; i++)
        {
            await using var request = container.CreateAsyncScope();
            var service = request.ServiceProvider.GetRequiredService<ITokenSessionService>();
            var result = await service.RefreshTokenAsync(signIn.RefreshToken, false, CancellationToken.None);
            Assert.True(result.IsSuccess);
            await AuthenticateAsync(result.Value.AccessToken, cookie: true);
        }

        await using var check = database.CreateContext();
        var ids = await check.RefreshTokens.Select(t => t.SessionId).ToListAsync();
        Assert.Equal(3, ids.Count);
        Assert.All(ids, id => Assert.Equal(sessionId, id));

        async Task AuthenticateAsync(string token, bool cookie)
        {
            await using var request = container.CreateAsyncScope();
            var context = new DefaultHttpContext { RequestServices = request.ServiceProvider };
            if (cookie)
            {
                context.Request.Headers.Cookie = $"{CookieNames.AccessToken}={token}";
            }
            else
            {
                context.Request.Headers.Authorization = $"Bearer {token}";
            }

            var result = await context.AuthenticateAsync(JwtBearerDefaults.AuthenticationScheme);
            Assert.True(result.Succeeded, result.Failure?.Message);
            Assert.Equal(user.Id.ToString(), result.Principal.FindFirstValue(ClaimTypes.NameIdentifier));
            var tokenId = Assert.Single(result.Principal.FindAll(JwtRegisteredClaimNames.Jti));
            Assert.True(tokenIds.Add(Guid.Parse(tokenId.Value)));
            var sessionClaims = result.Principal.FindAll(JwtRegisteredClaimNames.Sid);
            if (sessionId is { } id)
            {
                Assert.Equal(id.ToString(), Assert.Single(sessionClaims).Value);
            }
            else
            {
                Assert.Empty(sessionClaims);
            }
        }
    }
}
