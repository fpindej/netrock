using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MyProject.Api.Tests.Fixtures;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Persistence;
using MyProject.WebApi.Features.Authentication.Dtos.Login;
using MyProject.WebApi.Features.Authentication.Dtos.TwoFactor;

namespace MyProject.Api.Tests.Controllers;

public class TwoFactorSetupRefreshTests
{
    [Fact]
    public async Task Setup_RejectsOldAccessToken_AndReturnsRecoveryCodesAfterRefresh()
    {
        // Keep real Identity, JWT validation and caching. The standard API factory mocks all three.
        var database = Guid.NewGuid().ToString();
        await using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<HybridCache>();
                services.AddHybridCache();
                services.RemoveAll<DbContextOptions<MyProjectDbContext>>();
                services.AddScoped(_ => new DbContextOptionsBuilder<MyProjectDbContext>()
                    .UseInMemoryDatabase(database).Options);
            });
        });
        using var client = factory.CreateClient();
        const string username = "setup@example.com";
        const string password = "Test-Password123!";
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<ApplicationUser>>();
            var user = new ApplicationUser { UserName = username, Email = username, EmailConfirmed = true };
            Assert.True((await users.CreateAsync(user, password)).Succeeded);
        }

        using var login = await client.PostAsJsonAsync("/api/auth/login", new { username, password });
        var tokens = await login.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<AuthenticationResponse>();
        Assert.NotNull(tokens);
        client.DefaultRequestHeaders.Authorization = new("Bearer", tokens.AccessToken);

        using var setup = await client.PostAsync("/api/auth/two-factor/setup", null);
        var key = await setup.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<TwoFactorSetupResponse>();
        Assert.NotNull(key);
        var verification = new { code = AuthenticatorCode(key.SharedKey) };
        const string verifyUrl = "/api/auth/two-factor/verify-setup";
        using var stale = await client.PostAsJsonAsync(verifyUrl, verification);
        Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);
        await ProblemDetailsAssert.HasCodeAsync(stale, 401, "auth_not_authenticated");

        using var refresh = await client.PostAsJsonAsync("/api/auth/refresh", new { tokens.RefreshToken });
        var renewed = await refresh.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<AuthenticationResponse>();
        Assert.NotNull(renewed);
        client.DefaultRequestHeaders.Authorization = new("Bearer", renewed.AccessToken);

        using var verified = await client.PostAsJsonAsync(verifyUrl, verification);
        var result = await verified.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<TwoFactorVerifySetupResponse>();
        Assert.NotNull(result);
        Assert.Equal(10, result.RecoveryCodes.Count);
        Assert.All(result.RecoveryCodes, code => Assert.False(string.IsNullOrWhiteSpace(code)));

        // Enabling two-factor rotates the stamp again.
        using var staleAfterEnable = await client.PostAsJsonAsync(verifyUrl, verification);
        Assert.Equal(HttpStatusCode.Unauthorized, staleAfterEnable.StatusCode);
        await ProblemDetailsAssert.HasCodeAsync(staleAfterEnable, 401, "auth_not_authenticated");
    }

    private static string AuthenticatorCode(string sharedKey)
    {
        // Decode Identity's unpadded Base32 key and generate the same RFC 6238 code as an authenticator app.
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var key = new byte[sharedKey.Length * 5 / 8];
        var bits = 0;
        var buffer = 0;
        var index = 0;
        foreach (var character in sharedKey)
        {
            buffer = (buffer << 5) | alphabet.IndexOf(character);
            bits += 5;
            if (bits < 8) continue;
            bits -= 8;
            key[index++] = (byte)(buffer >> bits);
        }

        Span<byte> counter = stackalloc byte[8];
        BinaryPrimitives.WriteInt64BigEndian(counter, DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30);
        var hash = HMACSHA1.HashData(key, counter);
        var offset = hash[^1] & 15;
        var value = BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(offset)) & int.MaxValue;
        return (value % 1_000_000).ToString("D6");
    }
}
