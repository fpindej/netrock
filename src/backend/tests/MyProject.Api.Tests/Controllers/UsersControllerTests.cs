using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using MyProject.Api.Tests.Contracts;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Features.Audit.Dtos;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Application.Features.FileStorage.Dtos;
using MyProject.Application.Identity;
using MyProject.Application.Identity.Constants;
using MyProject.Application.Identity.Dtos;
using MyProject.Infrastructure.Caching.Services;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Infrastructure.Features.Authentication.Services;
using MyProject.Infrastructure.Identity.Services;
using MyProject.Infrastructure.Persistence;
using MyProject.Shared;

namespace MyProject.Api.Tests.Controllers;

public class UsersControllerTests : IClassFixture<CustomWebApplicationFactory>, IDisposable
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public UsersControllerTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _factory.ResetMocks();
        _client = factory.CreateClient();
    }

    public void Dispose() => _client.Dispose();

    private static HttpRequestMessage Get(string url, string? auth = null)
    {
        var msg = new HttpRequestMessage(HttpMethod.Get, url);
        if (auth is not null) msg.Headers.Add("Authorization", auth);
        return msg;
    }

    private static HttpRequestMessage Patch(string url, HttpContent content, string? auth = null)
    {
        var msg = new HttpRequestMessage(HttpMethod.Patch, url) { Content = content };
        if (auth is not null) msg.Headers.Add("Authorization", auth);
        return msg;
    }

    private static HttpRequestMessage Put(string url, HttpContent content, string? auth = null)
    {
        var msg = new HttpRequestMessage(HttpMethod.Put, url) { Content = content };
        if (auth is not null) msg.Headers.Add("Authorization", auth);
        return msg;
    }

    private static HttpRequestMessage Delete(string url, HttpContent? content = null, string? auth = null)
    {
        var msg = new HttpRequestMessage(HttpMethod.Delete, url) { Content = content };
        if (auth is not null) msg.Headers.Add("Authorization", auth);
        return msg;
    }

    private static MultipartFormDataContent CreateAvatarUpload(
        byte[]? data = null, string fileName = "photo.jpg", string contentType = "image/jpeg")
    {
        data ??= new byte[1024];
        var content = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(data);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        content.Add(fileContent, "File", fileName);
        return content;
    }


    [Fact]
    public async Task GetMySessions_Authenticated_ReturnsZero()
    {
        _factory.UserService.GetActiveSessionCountAsync(Arg.Any<CancellationToken>()).Returns(Result<int>.Success(0));
        var response = await _client.SendAsync(Get("/api/users/me/sessions", TestAuth.User()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<Dictionary<string, int>>();
        Assert.NotNull(body);
        Assert.Equal(0, body["activeCount"]);
    }

    [Fact]
    public async Task GetMySessions_Anonymous_Returns401()
    {
        var response = await _client.GetAsync("/api/users/me/sessions");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    #region GetMe

    [Fact]
    public async Task GetMe_Authenticated_Returns200()
    {
        _factory.UserService.GetCurrentUserAsync(Arg.Any<CancellationToken>())
            .Returns(Result<UserOutput>.Success(new UserOutput(
                Guid.NewGuid(), "test@example.com", "John", "Doe",
                null, null, false, ["User"], [])));

        var response = await _client.SendAsync(Get("/api/users/me", TestAuth.User()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<UserMeResponse>();
        Assert.NotNull(body);
        Assert.NotEqual(Guid.Empty, body.Id);
        Assert.Equal("test@example.com", body.Username);
        Assert.Equal("John", body.FirstName);
        Assert.Contains("User", body.Roles);
    }

    [Fact]
    public async Task GetMe_Unauthenticated_Returns401()
    {
        var response = await _client.SendAsync(Get("/api/users/me"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, 401, ErrorMessages.Auth.NotAuthenticated);
    }

    [Fact]
    public async Task GetMe_ServiceFailure_Returns400WithProblemDetails()
    {
        _factory.UserService.GetCurrentUserAsync(Arg.Any<CancellationToken>())
            .Returns(Result<UserOutput>.Failure(ErrorMessages.User.NotFound));

        var response = await _client.SendAsync(Get("/api/users/me", TestAuth.User()));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, 400, ErrorMessages.User.NotFound);
    }

    #endregion

    #region UpdateMe

    [Fact]
    public async Task UpdateMe_Authenticated_Returns200()
    {
        _factory.UserService.UpdateProfileAsync(
                Arg.Any<UpdateProfileInput>(), Arg.Any<CancellationToken>())
            .Returns(Result<UserOutput>.Success(new UserOutput(
                Guid.NewGuid(), "test@example.com", "Jane", "Doe",
                null, null, false, ["User"], [])));

        var response = await _client.SendAsync(
            Patch("/api/users/me", JsonContent.Create(new { FirstName = "Jane" }), TestAuth.User()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<UserMeResponse>();
        Assert.NotNull(body);
        Assert.Equal("Jane", body.FirstName);
    }

    [Fact]
    public async Task UpdateMe_Unauthenticated_Returns401()
    {
        var response = await _client.SendAsync(
            Patch("/api/users/me", JsonContent.Create(new { FirstName = "Jane" })));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    #endregion

    #region UploadAvatar

    [Fact]
    public async Task UploadAvatar_Authenticated_Returns200()
    {
        _factory.UserService.UploadAvatarAsync(
                Arg.Any<byte[]>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result<UserOutput>.Success(new UserOutput(
                Guid.NewGuid(), "test@example.com", "John", "Doe",
                null, null, true, ["User"], [])));

        var response = await _client.SendAsync(
            Put("/api/users/me/avatar", CreateAvatarUpload(), TestAuth.User()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<UserMeResponse>();
        Assert.NotNull(body);
        Assert.True(body.HasAvatar);
    }

    [Fact]
    public async Task UploadAvatar_Unauthenticated_Returns401()
    {
        var response = await _client.SendAsync(
            Put("/api/users/me/avatar", CreateAvatarUpload()));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task UploadAvatar_ServiceFailure_Returns400()
    {
        _factory.UserService.UploadAvatarAsync(
                Arg.Any<byte[]>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(Result<UserOutput>.Failure(ErrorMessages.Avatar.FileTooLarge));

        var response = await _client.SendAsync(
            Put("/api/users/me/avatar", CreateAvatarUpload(), TestAuth.User()));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, 400, ErrorMessages.Avatar.FileTooLarge);
    }

    #endregion

    #region RemoveAvatar

    [Fact]
    public async Task RemoveAvatar_Authenticated_Returns200()
    {
        _factory.UserService.RemoveAvatarAsync(Arg.Any<CancellationToken>())
            .Returns(Result<UserOutput>.Success(new UserOutput(
                Guid.NewGuid(), "test@example.com", "John", "Doe",
                null, null, false, ["User"], [])));

        var response = await _client.SendAsync(
            Delete("/api/users/me/avatar", auth: TestAuth.User()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<UserMeResponse>();
        Assert.NotNull(body);
        Assert.False(body.HasAvatar);
    }

    [Fact]
    public async Task RemoveAvatar_Unauthenticated_Returns401()
    {
        var response = await _client.SendAsync(
            Delete("/api/users/me/avatar"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    #endregion

    #region GetAvatar

    [Fact]
    public async Task GetAvatar_Exists_Returns200WithImage()
    {
        var imageBytes = new byte[] { 0x01, 0x02, 0x03 };
        var userId = Guid.Parse(TestAuthHandler.DefaultUserId);
        _factory.UserService.GetAvatarAsync(userId, Arg.Any<CancellationToken>())
            .Returns(Result<FileDownloadOutput>.Success(
                new FileDownloadOutput(imageBytes, "image/webp")));

        var response = await _client.SendAsync(
            Get($"/api/users/{userId}/avatar", TestAuth.User()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("image/webp", response.Content.Headers.ContentType?.MediaType);
        var content = await response.Content.ReadAsByteArrayAsync();
        Assert.Equal(imageBytes, content);
    }

    [Fact]
    public async Task GetAvatar_NotFound_Returns404()
    {
        var userId = Guid.NewGuid();
        _factory.UserService.GetAvatarAsync(userId, Arg.Any<CancellationToken>())
            .Returns(Result<FileDownloadOutput>.Failure(ErrorMessages.Avatar.NotFound, ErrorType.NotFound));

        var response = await _client.SendAsync(
            Get($"/api/users/{userId}/avatar", TestAuth.User()));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, 404, ErrorMessages.Avatar.NotFound);
    }

    [Fact]
    public async Task GetAvatar_Unauthenticated_Returns401()
    {
        var userId = Guid.NewGuid();

        var response = await _client.SendAsync(
            Get($"/api/users/{userId}/avatar"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    #endregion

    #region DeleteMe

    [Fact]
    public async Task DeleteMe_Authenticated_Returns204()
    {
        _factory.UserService.DeleteAccountAsync(
                Arg.Any<DeleteAccountInput>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Delete("/api/users/me", JsonContent.Create(new { Password = "MyPassword1!" }), TestAuth.User()));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task DeleteMe_Unauthenticated_Returns401()
    {
        var response = await _client.SendAsync(
            Delete("/api/users/me", JsonContent.Create(new { Password = "MyPassword1!" })));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task DeleteMe_ServiceFailure_Returns400WithProblemDetails()
    {
        _factory.UserService.DeleteAccountAsync(
                Arg.Any<DeleteAccountInput>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.User.DeleteInvalidPassword));

        var response = await _client.SendAsync(
            Delete("/api/users/me", JsonContent.Create(new { Password = "WrongPass1!" }), TestAuth.User()));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, 400, ErrorMessages.User.DeleteInvalidPassword);
    }

    #endregion

    #region GetMyAuditLog

    [Fact]
    public async Task GetMyAuditLog_Authenticated_Returns200()
    {
        _factory.AuditService.GetUserAuditEventsAsync(
                Arg.Any<Guid>(), 1, 10, Arg.Any<CancellationToken>())
            .Returns(new AuditEventListOutput([], 0, 1, 10));

        var response = await _client.SendAsync(
            Get("/api/users/me/audit?pageNumber=1&pageSize=10", TestAuth.User()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ListAuditEventsContract>();
        Assert.NotNull(body);
        Assert.Equal(0, body.TotalCount);
        Assert.Equal(1, body.PageNumber);
    }

    [Fact]
    public async Task GetMyAuditLog_Unauthenticated_Returns401()
    {
        var response = await _client.SendAsync(Get("/api/users/me/audit"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("pageNumber=0&pageSize=10")]
    [InlineData("pageNumber=1&pageSize=0")]
    [InlineData("pageNumber=1&pageSize=101")]
    public async Task GetMyAuditLog_InvalidPagination_Returns400ValidationFailed(string query)
    {
        var response = await _client.SendAsync(Get($"/api/users/me/audit?{query}", TestAuth.User()));

        await ProblemDetailsAssert.HasCodeAsync(response, 400, "validation_failed");
        await _factory.AuditService.DidNotReceiveWithAnyArgs()
            .GetUserAuditEventsAsync(default, default, default, default);
    }

    [Fact]
    public async Task GetMyAuditLog_WithEvents_ReturnsItems()
    {
        var events = new List<AuditEventOutput>
        {
            new(Guid.NewGuid(), Guid.NewGuid(), "LoginSuccess", null, null, null, DateTime.UtcNow)
        };
        _factory.AuditService.GetUserAuditEventsAsync(
                Arg.Any<Guid>(), 1, 10, Arg.Any<CancellationToken>())
            .Returns(new AuditEventListOutput(events, 1, 1, 10));

        var response = await _client.SendAsync(
            Get("/api/users/me/audit?pageNumber=1&pageSize=10", TestAuth.User()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ListAuditEventsContract>();
        Assert.NotNull(body);
        Assert.Single(body.Items);
        Assert.Equal(1, body.TotalCount);
    }

    #endregion

    #region Account authority

    [Fact]
    public async Task GetMe_SignedOperatorWithTenantRole_ReturnsOnlyPlatformAuthorityAndNoClaims()
    {
        await using var host = _factory.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.PostConfigure<AuthenticationOptions>(options =>
            {
                options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                options.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
            });
            services.RemoveAll<IUserService>();
            services.AddScoped<IUserService, UserService>();
            services.RemoveAll<HybridCache>();
            services.AddSingleton<HybridCache, NoOpHybridCache>();
            services.Configure<MvcOptions>(options => options.Filters.Add(new AuthorityClaimProbe()));
        }));
        using var client = host.CreateClient();
        await using var scope = host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<MyProjectDbContext>();
        var user = new ApplicationUser
        {
            Id = Guid.NewGuid(),
            UserName = "operator@example.com",
            NormalizedUserName = "OPERATOR@EXAMPLE.COM",
            Email = "operator@example.com",
            SecurityStamp = "stamp"
        };
        var operatorRole = new ApplicationRole
        {
            Id = Guid.NewGuid(),
            Name = "Operator",
            Scope = RoleScope.Platform,
            GrantsAllPermissions = true
        };
        var tenantRole = new ApplicationRole { Id = Guid.NewGuid(), Name = "Auditor", Scope = RoleScope.Tenant };
        db.AddRange(user, operatorRole, tenantRole,
            new IdentityUserRole<Guid> { UserId = user.Id, RoleId = operatorRole.Id },
            new IdentityUserRole<Guid> { UserId = user.Id, RoleId = tenantRole.Id },
            new IdentityRoleClaim<Guid>
            {
                RoleId = tenantRole.Id,
                ClaimType = AppPermissions.ClaimType,
                ClaimValue = AppPermissions.Users.View
            });
        var now = TimeProvider.System.GetUtcNow();
        var sessionId = Guid.NewGuid();
        db.Add(new UserSession
        {
            Id = sessionId,
            UserId = user.Id,
            CreatedAt = now.UtcDateTime,
            ExpiresAt = now.AddDays(1).UtcDateTime,
            IsPersistent = false
        });
        await db.SaveChangesAsync();
        var window = Assert.IsType<AccessTokenWindow>(
            AccessTokenWindow.TryCreate(now, TimeSpan.FromMinutes(10), now.AddDays(1).UtcDateTime));
        var token = await scope.ServiceProvider.GetRequiredService<ITokenProvider>()
            .GenerateAccessToken(user, sessionId, window);
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);

        var response = await client.GetAsync("/api/users/me");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("0", Assert.Single(response.Headers.GetValues(AuthorityClaimProbe.Header)));
        var body = await response.Content.ReadFromJsonAsync<UserMeResponse>();
        Assert.NotNull(body);
        Assert.Equal(["Operator"], body.Roles);
        Assert.Equal(AppPermissions.Platform.Order(StringComparer.Ordinal), body.Permissions.Order(StringComparer.Ordinal));
        Assert.DoesNotContain(AppPermissions.Wildcard, body.Permissions);
        Assert.DoesNotContain(AppPermissions.Users.View, body.Permissions);
    }

    // Reports how many role or permission claims the authorized principal carries on an account route.
    private sealed class AuthorityClaimProbe : IResultFilter
    {
        public const string Header = "X-Test-Authority-Claims";

        public void OnResultExecuting(ResultExecutingContext context)
        {
            var count = context.HttpContext.User.Claims.Count(claim =>
                claim.Type is ClaimTypes.Role or AppPermissions.ClaimType);
            context.HttpContext.Response.Headers[Header] = count.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        public void OnResultExecuted(ResultExecutedContext context) { }
    }

    #endregion
}
