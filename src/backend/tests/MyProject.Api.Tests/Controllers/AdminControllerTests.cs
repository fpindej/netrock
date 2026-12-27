using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using MyProject.Api.Tests.Contracts;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Audit.Dtos;
using MyProject.Application.Identity.Constants;
using MyProject.Infrastructure.Features.Admin.Extensions;
using MyProject.Infrastructure.Features.Authentication.Models;
using MyProject.Shared;
using MyProject.WebApi.Shared;

namespace MyProject.Api.Tests.Controllers;

public class AdminControllerTests : IClassFixture<CustomWebApplicationFactory>, IDisposable
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public AdminControllerTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _factory.ResetMocks();
        _client = factory.CreateClient();
    }

    public void Dispose() => _client.Dispose();

    private static HttpRequestMessage Get(string url, string auth)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.TryAddWithoutValidation("Authorization", auth);
        return request;
    }

    private static HttpRequestMessage Post(string url, string auth, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        request.Headers.TryAddWithoutValidation("Authorization", auth);
        return request;
    }

    private static HttpRequestMessage Put(string url, string auth, HttpContent? content = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = content };
        request.Headers.TryAddWithoutValidation("Authorization", auth);
        return request;
    }

    private static HttpRequestMessage Delete(string url, string auth)
    {
        var request = new HttpRequestMessage(HttpMethod.Delete, url);
        request.Headers.TryAddWithoutValidation("Authorization", auth);
        return request;
    }

    /// <summary>
    /// Asserts a 201 body of exactly <c>{"id": expectedId}</c> matching the frozen <see cref="CreatedContract"/>,
    /// and a root-relative Location to the read endpoint, never an absolute URL built from the internal API host.
    /// </summary>
    private static async Task AssertCreatedAsync(HttpResponseMessage response, Guid expectedId, string expectedLocation)
    {
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        var property = Assert.Single(body.EnumerateObject());
        Assert.Equal("id", property.Name);
        var contract = body.Deserialize<CreatedContract>(JsonSerializerOptions.Web);
        Assert.NotNull(contract);
        Assert.Equal(expectedId, contract.Id);

        var location = response.Headers.Location;
        Assert.NotNull(location);
        Assert.False(location.IsAbsoluteUri);
        Assert.Equal(expectedLocation, location.OriginalString);
    }


    #region ListUsers

    [Fact]
    public async Task ListUsers_WithPermission_Returns200()
    {
        _factory.AdminService.GetUsersAsync(1, 10, false, null, null, false, Arg.Any<CancellationToken>())
            .Returns(new AdminUserListOutput([], 0, 1, 10));

        var response = await _client.SendAsync(
            Get("/api/v1/admin/users?pageNumber=1&pageSize=10", TestAuth.WithPermissions(AppPermissions.PlatformUsers.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AdminUserListResponse>();
        Assert.NotNull(body);
        Assert.Equal(0, body.TotalCount);
        Assert.Equal(1, body.PageNumber);
        Assert.Equal(10, body.PageSize);
        Assert.NotNull(body.Items);
    }

    [Fact]
    public async Task ListUsers_NewestPending_MasksEmailAndPreservesCreationTime()
    {
        var created = DateTime.UnixEpoch;
        _factory.AdminService.GetUsersAsync(1, 1, false, null, AdminUserSort.Newest, true, Arg.Any<CancellationToken>())
            .Returns(new AdminUserListOutput(
            [
                new AdminUserOutput(Guid.NewGuid(), "other@test.com", null, null, null, null, false,
                    [], false, true, null, 0, false, false, false, created)
            ], 7, 1, 1));
        var response = await _client.SendAsync(
            Get("/api/v1/admin/users?pageSize=1&sort=Newest&pendingInvitationsOnly=true",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AdminUserListResponse>();
        Assert.NotNull(body);
        Assert.Equal(7, body.TotalCount);
        var item = Assert.Single(body.Items);
        Assert.Contains("***", item.Username);
        Assert.Contains("***", item.Email);
        Assert.Equal(created, item.CreatedAt);
    }

    [Fact]
    public async Task ListUsers_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Get("/api/v1/admin/users?pageNumber=1&pageSize=10", TestAuth.User()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task ListUsers_Unauthenticated_Returns401()
    {
        using var anonClient = _factory.CreateClient();

        var response = await anonClient.GetAsync("/api/v1/admin/users?pageNumber=1&pageSize=10");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ListUsers_Superuser_Returns200()
    {
        _factory.AdminService.GetUsersAsync(1, 10, true, null, null, false, Arg.Any<CancellationToken>())
            .Returns(new AdminUserListOutput([], 0, 1, 10));

        var response = await _client.SendAsync(
            Get("/api/v1/admin/users?pageNumber=1&pageSize=10", TestAuth.Superuser()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AdminUserListResponse>();
        Assert.NotNull(body);
        Assert.Equal(0, body.TotalCount);
        Assert.Equal(1, body.PageNumber);
        Assert.Equal(10, body.PageSize);
        Assert.NotNull(body.Items);
    }

    #endregion

    #region GetUser

    [Fact]
    public async Task GetUser_WithPermission_Returns200()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.GetUserByIdAsync(userId, Arg.Any<CancellationToken>())
            .Returns(Result<AdminUserOutput>.Success(new AdminUserOutput(
                userId, "user@test.com", "John", "Doe", null, null, false,
                ["User"], true, true, null, 0, false, false, false)));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users/{userId}", TestAuth.WithPermissions(AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.ViewPii)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AdminUserResponse>();
        Assert.NotNull(body);
        Assert.Equal(userId, body.Id);
        Assert.Equal("user@test.com", body.Username);
        Assert.Contains("User", body.Roles);
    }

    [Fact]
    public async Task GetUser_RequiresOperatorRecovery_SurvivesPiiMasking()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.GetUserByIdAsync(userId, Arg.Any<CancellationToken>())
            .Returns(Result<AdminUserOutput>.Success(new AdminUserOutput(
                userId, "user@test.com", "John", "Doe", null, null, false,
                ["Superuser"], true, true, null, 0, true, false, true)));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users/{userId}", TestAuth.WithPermissions(AppPermissions.PlatformUsers.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AdminUserResponse>();
        Assert.NotNull(body);
        Assert.NotEqual("user@test.com", body.Email);
        Assert.True(body.IsLockedOut);
        Assert.True(body.RequiresOperatorRecovery);
    }

    [Fact]
    public async Task GetUser_NotFound_Returns404WithProblemDetails()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.GetUserByIdAsync(userId, Arg.Any<CancellationToken>())
            .Returns(Result<AdminUserOutput>.Failure(ErrorMessages.Admin.UserNotFound, ErrorType.NotFound));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users/{userId}", TestAuth.WithPermissions(AppPermissions.PlatformUsers.View)));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, 404, ErrorMessages.Admin.UserNotFound);
    }

    [Fact]
    public async Task GetUser_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users/{Guid.NewGuid()}", TestAuth.User()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    #endregion

    #region PII Masking

    [Fact]
    public async Task ListUsers_ViewOnly_MasksPiiExceptSelf()
    {
        var callerId = Guid.Parse(TestAuthHandler.DefaultUserId);
        var otherId = Guid.NewGuid();
        _factory.AdminService.GetUsersAsync(1, 10, false, null, null, false, Arg.Any<CancellationToken>())
            .Returns(new AdminUserListOutput(
            [
                new AdminUserOutput(callerId, "caller@test.com", "Alice", "A", "+420111222333", null, false, ["User"], true, true, null, 0, false, false, false),
                new AdminUserOutput(otherId, "other@test.com", "Bob", "B", "+420999888777", null, false, ["User"], true, true, null, 0, false, false, false)
            ], 2, 1, 10));

        var response = await _client.SendAsync(
            Get("/api/v1/admin/users?pageNumber=1&pageSize=10", TestAuth.WithPermissions(AppPermissions.PlatformUsers.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AdminUserListResponse>();
        Assert.NotNull(body);
        Assert.Equal(2, body.Items.Count);

        var callerEntry = body.Items.Single(u => u.Id == callerId);
        Assert.Equal("caller@test.com", callerEntry.Email);
        Assert.Equal("+420111222333", callerEntry.PhoneNumber);

        var otherEntry = body.Items.Single(u => u.Id == otherId);
        Assert.NotEqual("other@test.com", otherEntry.Email);
        Assert.Contains("***", otherEntry.Email);
        Assert.Equal("***", otherEntry.PhoneNumber);
    }

    [Fact]
    public async Task GetUser_ViewOnly_OtherUser_ReturnsMaskedPii()
    {
        var otherId = Guid.NewGuid();
        _factory.AdminService.GetUserByIdAsync(otherId, Arg.Any<CancellationToken>())
            .Returns(Result<AdminUserOutput>.Success(new AdminUserOutput(
                otherId, "other@test.com", "Bob", "B", "+420999888777", null, false,
                ["User"], true, true, null, 0, false, false, false)));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users/{otherId}", TestAuth.WithPermissions(AppPermissions.PlatformUsers.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AdminUserResponse>();
        Assert.NotNull(body);
        Assert.NotEqual("other@test.com", body.Email);
        Assert.Contains("***", body.Email);
        Assert.NotEqual("other@test.com", body.Username);
        Assert.Equal("***", body.PhoneNumber);
        // Non-PII fields are preserved
        Assert.Equal("Bob", body.FirstName);
        Assert.Equal("B", body.LastName);
    }

    [Fact]
    public async Task GetUser_SelfView_WithoutViewPii_ReturnsUnmaskedPii()
    {
        var callerId = Guid.Parse(TestAuthHandler.DefaultUserId);
        _factory.AdminService.GetUserByIdAsync(callerId, Arg.Any<CancellationToken>())
            .Returns(Result<AdminUserOutput>.Success(new AdminUserOutput(
                callerId, "caller@test.com", "Alice", "A", "+420111222333", null, false,
                ["User"], true, true, null, 0, false, false, false)));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users/{callerId}", TestAuth.WithPermissions(AppPermissions.PlatformUsers.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AdminUserResponse>();
        Assert.NotNull(body);
        Assert.Equal("caller@test.com", body.Email);
        Assert.Equal("caller@test.com", body.Username);
        Assert.Equal("+420111222333", body.PhoneNumber);
    }

    [Fact]
    public async Task ListUsers_Superuser_ReturnsUnmaskedPii()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.GetUsersAsync(1, 10, true, null, null, false, Arg.Any<CancellationToken>())
            .Returns(new AdminUserListOutput(
            [
                new AdminUserOutput(userId, "user@test.com", "John", "D", "+420123456789", null, false, ["User"], true, true, null, 0, false, false, false)
            ], 1, 1, 10));

        var response = await _client.SendAsync(
            Get("/api/v1/admin/users?pageNumber=1&pageSize=10", TestAuth.Superuser()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AdminUserListResponse>();
        Assert.NotNull(body);
        Assert.Single(body.Items);
        Assert.Equal("user@test.com", body.Items[0].Email);
        Assert.Equal("+420123456789", body.Items[0].PhoneNumber);
    }

    /// <summary>
    /// Stubs the users list with the real search and ordering rules applied over <paramref name="users"/>,
    /// so a test sees what the controller hands the service and what a caller gets back.
    /// </summary>
    private void StubUserListFrom(params ApplicationUser[] users)
    {
        _factory.AdminService.GetUsersAsync(1, 10, Arg.Any<bool>(), Arg.Any<string?>(), null, false, Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var canViewPii = call.ArgAt<bool>(2);
                var search = call.ArgAt<string?>(3);
                var matched = users.AsQueryable()
                    .MatchingAdminSearch(search, canViewPii)
                    .OrderedForAdminList(canViewPii)
                    .AsEnumerable()
                    .Select(u => new AdminUserOutput(u.Id, u.UserName ?? string.Empty, u.FirstName, u.LastName,
                        null, null, false, ["User"], true, true, null, 0, false, false, false))
                    .ToList();
                return new AdminUserListOutput(matched, matched.Count, 1, 10);
            });
    }

    private static ApplicationUser ListedUser(string email, string firstName, string lastName) =>
        new() { Id = Guid.NewGuid(), UserName = email, Email = email, FirstName = firstName, LastName = lastName };

    [Theory]
    [InlineData("ceo@corp.com")]
    [InlineData("CEO@CORP.COM")]
    [InlineData("@corp.com")]
    [InlineData("corp.com")]
    public async Task ListUsers_WithoutViewPii_SearchByEmailOrDomain_ReturnsNoMatch(string search)
    {
        StubUserListFrom(ListedUser("ceo@corp.com", "Jane", "Smith"));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users?pageNumber=1&pageSize=10&search={Uri.EscapeDataString(search)}",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AdminUserListResponse>();
        Assert.NotNull(body);
        Assert.Equal(0, body.TotalCount);
        Assert.Empty(body.Items);
        await _factory.AdminService.Received(1).GetUsersAsync(1, 10, false, search, null, false, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("ceo@corp.com")]
    [InlineData("@corp.com")]
    public async Task ListUsers_WithViewPii_SearchByEmailOrDomain_Matches(string search)
    {
        StubUserListFrom(ListedUser("ceo@corp.com", "Jane", "Smith"));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users?pageNumber=1&pageSize=10&search={Uri.EscapeDataString(search)}",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.ViewPii)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AdminUserListResponse>();
        Assert.NotNull(body);
        Assert.Equal(1, body.TotalCount);
        Assert.Equal("ceo@corp.com", Assert.Single(body.Items).Email);
        await _factory.AdminService.Received(1).GetUsersAsync(1, 10, true, search, null, false, Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("jane")]
    [InlineData("SMITH")]
    public async Task ListUsers_WithoutViewPii_SearchByName_Matches(string search)
    {
        StubUserListFrom(ListedUser("ceo@corp.com", "Jane", "Smith"), ListedUser("other@corp.com", "Bob", "Jones"));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users?pageNumber=1&pageSize=10&search={search}",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AdminUserListResponse>();
        Assert.NotNull(body);
        var item = Assert.Single(body.Items);
        Assert.Equal("Smith", item.LastName);
        Assert.NotEqual("ceo@corp.com", item.Email);
    }

    [Fact]
    public async Task ListUsers_WithoutViewPii_OrdersByNameNotEmail()
    {
        StubUserListFrom(
            ListedUser("anna@test.com", "Anna", "Zeman"),
            ListedUser("boris@test.com", "Boris", "Adams"),
            ListedUser("cecil@test.com", "Cecil", "Moore"));

        var response = await _client.SendAsync(
            Get("/api/v1/admin/users?pageNumber=1&pageSize=10", TestAuth.WithPermissions(AppPermissions.PlatformUsers.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AdminUserListResponse>();
        Assert.NotNull(body);
        Assert.Equal(["Adams", "Moore", "Zeman"], body.Items.Select(u => u.LastName));
    }

    [Fact]
    public async Task ListUsers_WithViewPii_OrdersByEmail()
    {
        StubUserListFrom(
            ListedUser("anna@test.com", "Anna", "Zeman"),
            ListedUser("boris@test.com", "Boris", "Adams"),
            ListedUser("cecil@test.com", "Cecil", "Moore"));

        var response = await _client.SendAsync(
            Get("/api/v1/admin/users?pageNumber=1&pageSize=10",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.ViewPii)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AdminUserListResponse>();
        Assert.NotNull(body);
        Assert.Equal(["anna@test.com", "boris@test.com", "cecil@test.com"], body.Items.Select(u => u.Email));
    }

    [Fact]
    public async Task GetUser_Superuser_ReturnsUnmaskedPii()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.GetUserByIdAsync(userId, Arg.Any<CancellationToken>())
            .Returns(Result<AdminUserOutput>.Success(new AdminUserOutput(
                userId, "user@test.com", "John", "D", "+420123456789", null, false,
                ["User"], true, true, null, 0, false, false, false)));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users/{userId}", TestAuth.Superuser()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<AdminUserResponse>();
        Assert.NotNull(body);
        Assert.Equal("user@test.com", body.Email);
        Assert.Equal("user@test.com", body.Username);
        Assert.Equal("+420123456789", body.PhoneNumber);
    }

    #endregion

    #region AssignRole

    [Fact]
    public async Task AssignRole_WithPermission_Returns204()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.AssignRoleAsync(
                Arg.Any<Guid>(), userId, Arg.Any<AssignRoleInput>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Post($"/api/v1/admin/users/{userId}/roles",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.AssignRoles),
                JsonContent.Create(new { Role = "User" })));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task AssignRole_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Post($"/api/v1/admin/users/{Guid.NewGuid()}/roles",
                TestAuth.User(),
                JsonContent.Create(new { Role = "User" })));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task AssignRole_ServiceFailure_Returns400WithProblemDetails()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.AssignRoleAsync(
                Arg.Any<Guid>(), userId, Arg.Any<AssignRoleInput>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.Admin.RoleAssignAboveRank));

        var response = await _client.SendAsync(
            Post($"/api/v1/admin/users/{userId}/roles",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.AssignRoles),
                JsonContent.Create(new { Role = "Admin" })));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, 400, ErrorMessages.Admin.RoleAssignAboveRank);
    }

    [Fact]
    public async Task AssignRole_CustomRoleEscalation_Returns403()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.AssignRoleAsync(
                Arg.Any<Guid>(), userId, Arg.Any<AssignRoleInput>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.Admin.RoleAssignEscalation, ErrorType.Forbidden));

        var response = await _client.SendAsync(
            Post($"/api/v1/admin/users/{userId}/roles",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.AssignRoles),
                JsonContent.Create(new { Role = "PrivilegedRole" })));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, 403, ErrorMessages.Admin.RoleAssignEscalation);
    }

    [Fact]
    public async Task AssignRole_EmailNotVerified_Returns400()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.AssignRoleAsync(
                Arg.Any<Guid>(), userId, Arg.Any<AssignRoleInput>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.Admin.EmailVerificationRequired));

        var response = await _client.SendAsync(
            Post($"/api/v1/admin/users/{userId}/roles",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.AssignRoles),
                JsonContent.Create(new { Role = "User" })));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, 400, ErrorMessages.Admin.EmailVerificationRequired);
    }

    #endregion

    #region GetUserRoleAssignment

    [Fact]
    public async Task GetUserRoleAssignment_WithPermission_Returns200AndPassesIds()
    {
        var callerId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var userRoleId = Guid.NewGuid();
        var adminRoleId = Guid.NewGuid();
        var auditorId = Guid.NewGuid();
        _factory.AdminService.GetUserRoleAssignmentAsync(callerId, userId, Arg.Any<CancellationToken>())
            .Returns(Result<UserRoleAssignmentOutput>.Success(new UserRoleAssignmentOutput(
                UserHierarchyRelation.CallerOutranks, 200, 100, [new RoleReferenceOutput(adminRoleId, "Admin")],
                [new RoleReferenceOutput(userRoleId, "User")],
                true, true, false, true,
                [new AssignedRoleOutput(userRoleId, "User", 100, RoleScope.Tenant, true, true, null)],
                [
                    new AssignableRoleOutput(auditorId, "Auditor", 0, RoleScope.Tenant, false, false,
                        RoleAssignmentLockReason.PermissionsNotHeld, [AppPermissions.PlatformUsers.ViewPii])
                ])));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users/{userId}/role-assignment",
                TestAuth.WithUserAndPermissions(callerId, AppPermissions.PlatformUsers.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<UserRoleAssignmentResponse>();
        Assert.NotNull(body);
        Assert.Equal("CallerOutranks", body.Relation);
        Assert.Equal((200, 100), (body.CallerRank, body.TargetRank));
        Assert.Equal(new RoleReferenceResponse(adminRoleId, "Admin"), Assert.Single(body.CallerHighestRoles));
        Assert.Equal(new RoleReferenceResponse(userRoleId, "User"), Assert.Single(body.TargetHighestRoles));
        Assert.True(body.CanManage);
        Assert.True(body.CanAssignRoles);
        Assert.False(body.CanManageTwoFactor);
        Assert.True(body.CanViewAuditTrail);
        Assert.Equal(new AssignedRoleResponse(userRoleId, "User", 100, "Tenant", true, true, null),
            Assert.Single(body.CurrentRoles));
        var auditor = Assert.Single(body.AssignableRoles);
        Assert.Equal((auditorId, "Auditor", false, "PermissionsNotHeld"),
            (auditor.Id, auditor.Name, auditor.CanAssign, auditor.LockReason));
        Assert.Equal([AppPermissions.PlatformUsers.ViewPii], auditor.MissingPermissions);
    }

    [Fact]
    public async Task GetUserRoleAssignment_Enums_SerializeAsStringsAndNullWhenUnlocked()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.GetUserRoleAssignmentAsync(Arg.Any<Guid>(), userId, Arg.Any<CancellationToken>())
            .Returns(Result<UserRoleAssignmentOutput>.Success(new UserRoleAssignmentOutput(
                UserHierarchyRelation.SameRank, 200, 200, [], [], false, false, false, false,
                [
                    new AssignedRoleOutput(Guid.NewGuid(), "Admin", 200, RoleScope.Tenant, true, false,
                        RoleAssignmentLockReason.TargetNotOutranked)
                ],
                [
                    new AssignableRoleOutput(Guid.NewGuid(), "Support", 0, RoleScope.Tenant, false, true, null, [])
                ])));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users/{userId}/role-assignment", TestAuth.WithPermissions(AppPermissions.PlatformUsers.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        Assert.Equal(JsonValueKind.String, root.GetProperty("relation").ValueKind);
        Assert.Equal("SameRank", root.GetProperty("relation").GetString());
        Assert.Equal("TargetNotOutranked", root.GetProperty("currentRoles")[0].GetProperty("lockReason").GetString());
        Assert.Equal(JsonValueKind.Null, root.GetProperty("assignableRoles")[0].GetProperty("lockReason").ValueKind);
        Assert.Equal("Tenant", root.GetProperty("assignableRoles")[0].GetProperty("scope").GetString());
    }

    [Fact]
    public async Task GetUserRoleAssignment_UserNotFound_Returns404()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.GetUserRoleAssignmentAsync(Arg.Any<Guid>(), userId, Arg.Any<CancellationToken>())
            .Returns(Result<UserRoleAssignmentOutput>.Failure(ErrorMessages.Admin.UserNotFound, ErrorType.NotFound));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users/{userId}/role-assignment", TestAuth.WithPermissions(AppPermissions.PlatformUsers.View)));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, 404, ErrorMessages.Admin.UserNotFound);
    }

    [Fact]
    public async Task GetUserRoleAssignment_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users/{Guid.NewGuid()}/role-assignment",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.AssignRoles, AppPermissions.PlatformRoles.View)));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await _factory.AdminService.DidNotReceive().GetUserRoleAssignmentAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetUserRoleAssignment_Unauthenticated_Returns401()
    {
        using var anonClient = _factory.CreateClient();

        var response = await anonClient.GetAsync($"/api/v1/admin/users/{Guid.NewGuid()}/role-assignment");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    #endregion

    #region RemoveRole

    [Fact]
    public async Task RemoveRole_WithPermission_Returns204()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.RemoveRoleAsync(
                Arg.Any<Guid>(), userId, "User", Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Delete($"/api/v1/admin/users/{userId}/roles/User",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.AssignRoles)));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task RemoveRole_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Delete($"/api/v1/admin/users/{Guid.NewGuid()}/roles/User", TestAuth.User()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    #endregion

    #region AssignRoleById

    [Fact]
    public async Task AssignRoleById_WithPermission_PassesBothIdsAndReturns204()
    {
        var userId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        _factory.AdminService.AssignRoleByIdAsync(
                Arg.Any<Guid>(), userId, roleId, Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/users/{userId}/role-assignments/{roleId}",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.AssignRoles)));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await _factory.AdminService.Received(1).AssignRoleByIdAsync(
            Arg.Any<Guid>(), userId, roleId, Arg.Any<CancellationToken>());
        await _factory.AdminService.DidNotReceive().AssignRoleAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<AssignRoleInput>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task AssignRoleById_Unauthenticated_Returns401()
    {
        var response = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Put,
            $"/api/v1/admin/users/{Guid.NewGuid()}/role-assignments/{Guid.NewGuid()}"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task AssignRoleById_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Put($"/api/v1/admin/users/{Guid.NewGuid()}/role-assignments/{Guid.NewGuid()}",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.View, AppPermissions.PlatformRoles.View)));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await _factory.AdminService.DidNotReceive().AssignRoleByIdAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("User")]
    [InlineData("not-a-guid")]
    public async Task AssignRoleById_RoleSegmentNotAGuid_Returns404WithoutCallingTheService(string roleSegment)
    {
        var response = await _client.SendAsync(
            Put($"/api/v1/admin/users/{Guid.NewGuid()}/role-assignments/{roleSegment}",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.AssignRoles)));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await _factory.AdminService.DidNotReceive().AssignRoleByIdAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _factory.AdminService.DidNotReceive().AssignRoleAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<AssignRoleInput>(), Arg.Any<CancellationToken>());
    }

    public static TheoryData<string, ErrorType, int> AssignRoleByIdFailures() => new()
    {
        { ErrorMessages.Admin.RoleNotFound.Code, ErrorType.NotFound, 404 },
        { ErrorMessages.Admin.UserNotFound.Code, ErrorType.NotFound, 404 },
        { ErrorMessages.Admin.HierarchyInsufficient.Code, ErrorType.Validation, 400 },
        { ErrorMessages.Admin.RoleAssignAboveRank.Code, ErrorType.Validation, 400 },
        { ErrorMessages.Admin.RoleAlreadyAssigned.Code, ErrorType.Validation, 400 },
        { ErrorMessages.Admin.EmailVerificationRequired.Code, ErrorType.Validation, 400 },
        { ErrorMessages.Admin.RoleAssignFailed.Code, ErrorType.Validation, 400 },
        { ErrorMessages.Admin.RoleAssignEscalation.Code, ErrorType.Forbidden, 403 }
    };

    [Theory]
    [MemberData(nameof(AssignRoleByIdFailures))]
    public async Task AssignRoleById_ServiceFailure_ReturnsProblemDetails(string code, ErrorType errorType,
        int status)
    {
        var error = AdminErrorByCode(code);
        var userId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        _factory.AdminService.AssignRoleByIdAsync(Arg.Any<Guid>(), userId, roleId, Arg.Any<CancellationToken>())
            .Returns(Result.Failure(error, errorType));

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/users/{userId}/role-assignments/{roleId}",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.AssignRoles)));

        Assert.Equal(status, (int)response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, status, error);
    }

    #endregion

    #region RemoveRoleById

    [Fact]
    public async Task RemoveRoleById_WithPermission_PassesBothIdsAndReturns204()
    {
        var userId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        _factory.AdminService.RemoveRoleByIdAsync(
                Arg.Any<Guid>(), userId, roleId, Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Delete($"/api/v1/admin/users/{userId}/role-assignments/{roleId}",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.AssignRoles)));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await _factory.AdminService.Received(1).RemoveRoleByIdAsync(
            Arg.Any<Guid>(), userId, roleId, Arg.Any<CancellationToken>());
        await _factory.AdminService.DidNotReceive().RemoveRoleAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task RemoveRoleById_Unauthenticated_Returns401()
    {
        var response = await _client.SendAsync(new HttpRequestMessage(HttpMethod.Delete,
            $"/api/v1/admin/users/{Guid.NewGuid()}/role-assignments/{Guid.NewGuid()}"));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task RemoveRoleById_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Delete($"/api/v1/admin/users/{Guid.NewGuid()}/role-assignments/{Guid.NewGuid()}",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.View, AppPermissions.PlatformRoles.View)));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await _factory.AdminService.DidNotReceive().RemoveRoleByIdAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("User")]
    [InlineData("not-a-guid")]
    public async Task RemoveRoleById_RoleSegmentNotAGuid_Returns404WithoutCallingTheService(string roleSegment)
    {
        var response = await _client.SendAsync(
            Delete($"/api/v1/admin/users/{Guid.NewGuid()}/role-assignments/{roleSegment}",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.AssignRoles)));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await _factory.AdminService.DidNotReceive().RemoveRoleByIdAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _factory.AdminService.DidNotReceive().RemoveRoleAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    public static TheoryData<string, ErrorType, int> RemoveRoleByIdFailures() => new()
    {
        { ErrorMessages.Admin.RoleNotFound.Code, ErrorType.NotFound, 404 },
        { ErrorMessages.Admin.UserNotFound.Code, ErrorType.NotFound, 404 },
        { ErrorMessages.Admin.RoleSelfRemove.Code, ErrorType.Validation, 400 },
        { ErrorMessages.Admin.HierarchyInsufficient.Code, ErrorType.Validation, 400 },
        { ErrorMessages.Admin.RoleRemoveAboveRank.Code, ErrorType.Validation, 400 },
        { ErrorMessages.Admin.RoleNotAssigned.Code, ErrorType.Validation, 400 },
        { ErrorMessages.Admin.LastRoleHolder.Code, ErrorType.Validation, 400 },
        { ErrorMessages.Admin.RoleRemoveFailed.Code, ErrorType.Validation, 400 }
    };

    [Theory]
    [MemberData(nameof(RemoveRoleByIdFailures))]
    public async Task RemoveRoleById_ServiceFailure_ReturnsProblemDetails(string code, ErrorType errorType,
        int status)
    {
        var error = AdminErrorByCode(code);
        var userId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        _factory.AdminService.RemoveRoleByIdAsync(Arg.Any<Guid>(), userId, roleId, Arg.Any<CancellationToken>())
            .Returns(Result.Failure(error, errorType));

        var response = await _client.SendAsync(
            Delete($"/api/v1/admin/users/{userId}/role-assignments/{roleId}",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.AssignRoles)));

        Assert.Equal(status, (int)response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, status, error);
    }

    /// <summary>Finds the <see cref="ErrorMessages.Admin"/> entry with this wire code.</summary>
    private static Error AdminErrorByCode(string code) =>
        typeof(ErrorMessages.Admin).GetFields()
            .Select(field => field.GetValue(null))
            .OfType<Error>()
            .Single(error => error.Code == code);

    #endregion

    #region LockUser

    [Fact]
    public async Task LockUser_WithPermission_Returns204()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.LockUserAsync(Arg.Any<Guid>(), userId, Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Post($"/api/v1/admin/users/{userId}/lock", TestAuth.WithPermissions(AppPermissions.PlatformUsers.Manage)));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task LockUser_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Post($"/api/v1/admin/users/{Guid.NewGuid()}/lock", TestAuth.User()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    #endregion

    #region UnlockUser

    [Fact]
    public async Task UnlockUser_WithPermission_Returns204()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.UnlockUserAsync(Arg.Any<Guid>(), userId, Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Post($"/api/v1/admin/users/{userId}/unlock", TestAuth.WithPermissions(AppPermissions.PlatformUsers.Manage)));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    #endregion

    #region DeleteUser

    [Fact]
    public async Task DeleteUser_WithPermission_Returns204()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.DeleteUserAsync(Arg.Any<Guid>(), userId, Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Delete($"/api/v1/admin/users/{userId}", TestAuth.WithPermissions(AppPermissions.PlatformUsers.Manage)));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task DeleteUser_NotFound_Returns404WithProblemDetails()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.DeleteUserAsync(Arg.Any<Guid>(), userId, Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.Admin.UserNotFound, ErrorType.NotFound));

        var response = await _client.SendAsync(
            Delete($"/api/v1/admin/users/{userId}", TestAuth.WithPermissions(AppPermissions.PlatformUsers.Manage)));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, 404, ErrorMessages.Admin.UserNotFound);
    }

    [Fact]
    public async Task DeleteUser_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Delete($"/api/v1/admin/users/{Guid.NewGuid()}", TestAuth.User()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    #endregion

    #region VerifyEmail

    [Fact]
    public async Task VerifyEmail_WithPermission_Returns204()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.VerifyEmailAsync(Arg.Any<Guid>(), userId, Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Post($"/api/v1/admin/users/{userId}/verify-email", TestAuth.WithPermissions(AppPermissions.PlatformUsers.Manage)));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task VerifyEmail_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Post($"/api/v1/admin/users/{Guid.NewGuid()}/verify-email", TestAuth.User()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task VerifyEmail_NotFound_Returns404()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.VerifyEmailAsync(Arg.Any<Guid>(), userId, Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.Admin.UserNotFound, ErrorType.NotFound));

        var response = await _client.SendAsync(
            Post($"/api/v1/admin/users/{userId}/verify-email", TestAuth.WithPermissions(AppPermissions.PlatformUsers.Manage)));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, 404, ErrorMessages.Admin.UserNotFound);
    }

    [Fact]
    public async Task VerifyEmail_AlreadyVerified_Returns400()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.VerifyEmailAsync(Arg.Any<Guid>(), userId, Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.Auth.EmailAlreadyVerified));

        var response = await _client.SendAsync(
            Post($"/api/v1/admin/users/{userId}/verify-email", TestAuth.WithPermissions(AppPermissions.PlatformUsers.Manage)));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, 400, ErrorMessages.Auth.EmailAlreadyVerified);
    }

    #endregion

    #region SendPasswordReset

    [Fact]
    public async Task SendPasswordReset_WithPermission_Returns204()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.SendPasswordResetAsync(Arg.Any<Guid>(), userId, Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Post($"/api/v1/admin/users/{userId}/send-password-reset", TestAuth.WithPermissions(AppPermissions.PlatformUsers.Manage)));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task SendPasswordReset_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Post($"/api/v1/admin/users/{Guid.NewGuid()}/send-password-reset", TestAuth.User()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task SendPasswordReset_NotFound_Returns404()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.SendPasswordResetAsync(Arg.Any<Guid>(), userId, Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.Admin.UserNotFound, ErrorType.NotFound));

        var response = await _client.SendAsync(
            Post($"/api/v1/admin/users/{userId}/send-password-reset", TestAuth.WithPermissions(AppPermissions.PlatformUsers.Manage)));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, 404, ErrorMessages.Admin.UserNotFound);
    }

    #endregion

    #region CreateUser

    [Fact]
    public async Task CreateUser_WithPermission_Returns201WithIdAndLocation()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.CreateUserAsync(Arg.Any<Guid>(), Arg.Any<CreateUserInput>(), Arg.Any<CancellationToken>())
            .Returns(Result<Guid>.Success(userId));

        var response = await _client.SendAsync(
            Post("/api/v1/admin/users",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.Manage),
                JsonContent.Create(new { Email = "new@test.com", FirstName = "John", LastName = "Doe" })));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await AssertCreatedAsync(response, userId, $"/api/v1/admin/users/{userId}");
    }

    [Fact]
    public async Task CreateUser_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Post("/api/v1/admin/users",
                TestAuth.User(),
                JsonContent.Create(new { Email = "new@test.com" })));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task CreateUser_DuplicateEmail_Returns400()
    {
        _factory.AdminService.CreateUserAsync(Arg.Any<Guid>(), Arg.Any<CreateUserInput>(), Arg.Any<CancellationToken>())
            .Returns(Result<Guid>.Failure(ErrorMessages.Admin.EmailAlreadyRegistered));

        var response = await _client.SendAsync(
            Post("/api/v1/admin/users",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.Manage),
                JsonContent.Create(new { Email = "existing@test.com" })));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, 400, ErrorMessages.Admin.EmailAlreadyRegistered);
    }

    #endregion

    #region Roles CRUD

    [Fact]
    public async Task ListRoles_WithPermission_Returns200()
    {
        _factory.AdminService.GetRolesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new List<AdminRoleOutput>
            {
                new(Guid.NewGuid(), "Account support", "Support role", false, 3, ["platform.users.view", "platform.roles.manage"], 200,
                    RoleScope.Platform, false, false, false, true, RoleLockReason.RankEqualsCaller, []),
                new(Guid.NewGuid(), "Superuser", "Platform operator role", true, 1, [], 300, RoleScope.Platform, true,
                    false, false, false, RoleLockReason.RankAboveCaller, [])
            });

        var response = await _client.SendAsync(
            Get("/api/v1/admin/roles", TestAuth.WithPermissions(AppPermissions.PlatformRoles.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<List<AdminRoleResponse>>();
        Assert.NotNull(body);
        Assert.Equal(2, body.Count);
        Assert.Equal("Account support", body[0].Name);
        Assert.NotEqual(Guid.Empty, body[0].Id);
        Assert.Equal(200, body[0].Rank);
        Assert.Equal("Platform", body[0].Scope);
        Assert.False(body[0].GrantsAllPermissions);
        Assert.Equal("Platform", body[1].Scope);
        Assert.True(body[1].GrantsAllPermissions);
        Assert.False(body[0].CanManage);
        Assert.True(body[0].HeldByCaller);
        Assert.Equal("RankEqualsCaller", body[0].LockReason);
        Assert.Empty(body[0].MissingPermissions);
        Assert.Equal("RankAboveCaller", body[1].LockReason);
    }

    [Fact]
    public async Task ListRoles_PassesCallerId()
    {
        var callerId = Guid.NewGuid();
        _factory.AdminService.GetRolesAsync(callerId, Arg.Any<CancellationToken>())
            .Returns(new List<AdminRoleOutput>
            {
                new(Guid.NewGuid(), "Custom", null, false, 0, [], 0, RoleScope.Tenant, false, true, true, false,
                    null, [])
            });

        var response = await _client.SendAsync(
            Get("/api/v1/admin/roles", TestAuth.WithUserAndPermissions(callerId, AppPermissions.PlatformRoles.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<List<AdminRoleResponse>>();
        Assert.NotNull(body);
        Assert.True(Assert.Single(body).CanManage);
    }

    [Fact]
    public async Task ListRoles_LockReason_SerializesAsStringAndNullWhenManageable()
    {
        _factory.AdminService.GetRolesAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new List<AdminRoleOutput>
            {
                new(Guid.NewGuid(), "Auditor", null, false, 0, [AppPermissions.PlatformUsers.ViewPii], 0, RoleScope.Tenant,
                    false, false, false, false, RoleLockReason.PermissionsNotHeld, [AppPermissions.PlatformUsers.ViewPii]),
                new(Guid.NewGuid(), "Support", null, false, 0, [], 0, RoleScope.Tenant, false, true, true, false,
                    null, [])
            });

        var response = await _client.SendAsync(
            Get("/api/v1/admin/roles", TestAuth.WithPermissions(AppPermissions.PlatformRoles.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var locked = json.RootElement[0];
        Assert.Equal(JsonValueKind.String, locked.GetProperty("lockReason").ValueKind);
        Assert.Equal("PermissionsNotHeld", locked.GetProperty("lockReason").GetString());
        Assert.Equal(AppPermissions.PlatformUsers.ViewPii, locked.GetProperty("missingPermissions")[0].GetString());
        Assert.Equal(JsonValueKind.Null, json.RootElement[1].GetProperty("lockReason").ValueKind);
    }

    [Fact]
    public async Task GetRoleAuthority_WithPermission_Returns200AndPassesCallerId()
    {
        var callerId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        _factory.RoleManagementService.GetCallerAuthorityAsync(callerId, Arg.Any<CancellationToken>())
            .Returns(new CallerRoleAuthorityOutput(200, [new RoleReferenceOutput(adminId, "Admin")], true,
                new RankRangeOutput(0, 199, false), 300));

        var response = await _client.SendAsync(
            Get("/api/v1/admin/roles/authority",
                TestAuth.WithUserAndPermissions(callerId, AppPermissions.PlatformRoles.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<CallerRoleAuthorityResponse>();
        Assert.NotNull(body);
        Assert.Equal(200, body.Rank);
        Assert.Equal(new RoleReferenceResponse(adminId, "Admin"), Assert.Single(body.HighestRoles));
        Assert.True(body.CanManageRoles);
        Assert.Equal(new RankRangeResponse(0, 199, false), body.NewRoleRankRange);
        Assert.Equal(300, body.TenantRankCeiling);
    }

    [Fact]
    public async Task GetRoleAuthority_RankZeroCaller_SerializesNullRangeAndCeiling()
    {
        _factory.RoleManagementService.GetCallerAuthorityAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new CallerRoleAuthorityOutput(0, [], false, null, null));

        var response = await _client.SendAsync(
            Get("/api/v1/admin/roles/authority", TestAuth.WithPermissions(AppPermissions.PlatformRoles.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("newRoleRankRange").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("tenantRankCeiling").ValueKind);
        Assert.Equal(0, json.RootElement.GetProperty("highestRoles").GetArrayLength());
    }

    [Fact]
    public async Task GetRoleAuthority_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Get("/api/v1/admin/roles/authority", TestAuth.User()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task GetRoleAuthority_Unauthenticated_Returns401()
    {
        using var anonClient = _factory.CreateClient();

        var response = await anonClient.GetAsync("/api/v1/admin/roles/authority");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ListRoles_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Get("/api/v1/admin/roles", TestAuth.User()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task GetRole_WithPermission_Returns200()
    {
        var roleId = Guid.NewGuid();
        _factory.RoleManagementService.GetRoleDetailAsync(roleId, Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result<RoleDetailOutput>.Success(
                new RoleDetailOutput(roleId, "Admin", "Admin role", true, [], 5, 200, RoleScope.Tenant, false, false,
                    true, true, RoleLockReason.RankEqualsCaller, [], null, null, [])));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/roles/{roleId}", TestAuth.WithPermissions(AppPermissions.PlatformRoles.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<RoleDetailResponse>();
        Assert.NotNull(body);
        Assert.Equal(roleId, body.Id);
        Assert.Equal("Admin", body.Name);
        Assert.NotNull(body.Permissions);
        Assert.Equal(200, body.Rank);
        Assert.Equal("Tenant", body.Scope);
        Assert.False(body.GrantsAllPermissions);
        Assert.False(body.CanManage);
        Assert.True(body.CanEditDescription);
    }

    [Fact]
    public async Task GetRole_PlatformRole_SerializesScopeAsString()
    {
        var roleId = Guid.NewGuid();
        _factory.RoleManagementService.GetRoleDetailAsync(roleId, Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result<RoleDetailOutput>.Success(
                new RoleDetailOutput(roleId, "Superuser", null, true, [], 1, 3, RoleScope.Platform, true, false,
                    false, false, RoleLockReason.RankAboveCaller, [], null, null, [])));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/roles/{roleId}", TestAuth.WithPermissions(AppPermissions.PlatformRoles.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(JsonValueKind.String, json.RootElement.GetProperty("scope").ValueKind);
        Assert.Equal("Platform", json.RootElement.GetProperty("scope").GetString());
        Assert.True(json.RootElement.GetProperty("grantsAllPermissions").GetBoolean());
    }

    [Fact]
    public async Task GetRole_PassesCallerId()
    {
        var roleId = Guid.NewGuid();
        var callerId = Guid.NewGuid();
        _factory.RoleManagementService.GetRoleDetailAsync(roleId, callerId, Arg.Any<CancellationToken>())
            .Returns(Result<RoleDetailOutput>.Success(
                new RoleDetailOutput(roleId, "Custom", null, false, [], 0, 0, RoleScope.Tenant, false, true, true,
                    false, null, [], new RankRangeOutput(0, 199, false), false, [AppPermissions.PlatformUsers.View])));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/roles/{roleId}",
                TestAuth.WithUserAndPermissions(callerId, AppPermissions.PlatformRoles.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<RoleDetailResponse>();
        Assert.NotNull(body);
        Assert.True(body.CanManage);
        Assert.Null(body.LockReason);
        Assert.Empty(body.MissingPermissions);
        Assert.Equal(new RankRangeResponse(0, 199, false), body.RankRange);
        Assert.False(body.HasUnverifiedHolders);
        Assert.Equal([AppPermissions.PlatformUsers.View], body.GrantablePermissions);
    }

    [Fact]
    public async Task GetRole_LockedRole_SerializesReasonAndNullRange()
    {
        var roleId = Guid.NewGuid();
        _factory.RoleManagementService.GetRoleDetailAsync(roleId, Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result<RoleDetailOutput>.Success(
                new RoleDetailOutput(roleId, "Auditor", null, false, [AppPermissions.PlatformUsers.ViewPii], 0, 0,
                    RoleScope.Tenant, false, false, false, false, RoleLockReason.PermissionsNotHeld,
                    [AppPermissions.PlatformUsers.ViewPii], null, null, [])));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/roles/{roleId}", TestAuth.WithPermissions(AppPermissions.PlatformRoles.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("PermissionsNotHeld", json.RootElement.GetProperty("lockReason").GetString());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("rankRange").ValueKind);
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("hasUnverifiedHolders").ValueKind);
        Assert.Equal(0, json.RootElement.GetProperty("grantablePermissions").GetArrayLength());
    }

    [Fact]
    public async Task GetRole_NotFound_Returns404WithProblemDetails()
    {
        var roleId = Guid.NewGuid();
        _factory.RoleManagementService.GetRoleDetailAsync(roleId, Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result<RoleDetailOutput>.Failure(ErrorMessages.Roles.RoleNotFound, ErrorType.NotFound));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/roles/{roleId}", TestAuth.WithPermissions(AppPermissions.PlatformRoles.View)));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, 404, ErrorMessages.Roles.RoleNotFound);
    }

    [Fact]
    public async Task CreateRole_WithPermission_Returns201WithIdAndLocation()
    {
        // The caller id is the audit actor, so it must reach the service unchanged
        var callerId = Guid.NewGuid();
        var roleId = Guid.NewGuid();
        _factory.RoleManagementService.CreateRoleAsync(Arg.Any<CreateRoleInput>(), callerId, Arg.Any<CancellationToken>())
            .Returns(Result<Guid>.Success(roleId));

        var response = await _client.SendAsync(
            Post("/api/v1/admin/roles",
                TestAuth.WithUserAndPermissions(callerId, AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { Name = "CustomRole", Description = "A custom role" })));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await AssertCreatedAsync(response, roleId, $"/api/v1/admin/roles/{roleId}");
    }

    [Fact]
    public async Task CreateRole_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Post("/api/v1/admin/roles",
                TestAuth.WithPermissions(AppPermissions.PlatformRoles.View),
                JsonContent.Create(new { Name = "CustomRole" })));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task UpdateRole_WithPermission_Returns204()
    {
        var roleId = Guid.NewGuid();
        var callerId = Guid.NewGuid();
        _factory.RoleManagementService.UpdateRoleAsync(roleId, Arg.Any<UpdateRoleInput>(), callerId, Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{roleId}",
                TestAuth.WithUserAndPermissions(callerId, AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { Name = "NewName" })));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Theory]
    [InlineData(150, 150)]
    [InlineData(null, 0)]
    public async Task CreateRole_Rank_ReachesTheServiceDefaultingToZero(int? sentRank, int expectedRank)
    {
        _factory.RoleManagementService.CreateRoleAsync(Arg.Any<CreateRoleInput>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result<Guid>.Success(Guid.NewGuid()));
        object body = sentRank is { } rank ? new { Name = "Support", Rank = rank } : new { Name = "Support" };

        var response = await _client.SendAsync(
            Post("/api/v1/admin/roles", TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage), JsonContent.Create(body)));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        await _factory.RoleManagementService.Received(1).CreateRoleAsync(
            Arg.Is<CreateRoleInput>(i => i.Name == "Support" && i.Rank == expectedRank),
            Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CreateRole_NegativeRank_Returns400ValidationFailed()
    {
        var response = await _client.SendAsync(
            Post("/api/v1/admin/roles", TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { Name = "Support", Rank = -1 })));

        await ProblemDetailsAssert.HasCodeAsync(response, 400, ProblemFactory.ValidationFailedCode);
        await _factory.RoleManagementService.DidNotReceive().CreateRoleAsync(
            Arg.Any<CreateRoleInput>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [MemberData(nameof(RankFailures))]
    public async Task CreateRole_RankRejected_Returns400WithCode(string errorCode)
    {
        var error = RankError(errorCode);
        _factory.RoleManagementService.CreateRoleAsync(Arg.Any<CreateRoleInput>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result<Guid>.Failure(error));

        var response = await _client.SendAsync(
            Post("/api/v1/admin/roles", TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { Name = "Support", Rank = 250 })));

        await ProblemDetailsAssert.MatchesAsync(response, 400, error);
    }

    [Fact]
    public async Task UpdateRole_RankOnly_ReachesTheService()
    {
        var roleId = Guid.NewGuid();
        _factory.RoleManagementService.UpdateRoleAsync(roleId, Arg.Any<UpdateRoleInput>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{roleId}", TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { Rank = 150 })));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await _factory.RoleManagementService.Received(1).UpdateRoleAsync(roleId,
            Arg.Is<UpdateRoleInput>(i => i.Name == null && i.Description == null && i.Rank == 150),
            Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateRole_WithoutRank_KeepsTheRank()
    {
        var roleId = Guid.NewGuid();
        _factory.RoleManagementService.UpdateRoleAsync(roleId, Arg.Any<UpdateRoleInput>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        await _client.SendAsync(
            Put($"/api/v1/admin/roles/{roleId}", TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { Description = "Support desk" })));

        await _factory.RoleManagementService.Received(1).UpdateRoleAsync(roleId,
            Arg.Is<UpdateRoleInput>(i => i.Rank == null), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task UpdateRole_NegativeRank_Returns400ValidationFailed()
    {
        var roleId = Guid.NewGuid();

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{roleId}", TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { Rank = -1 })));

        await ProblemDetailsAssert.HasCodeAsync(response, 400, ProblemFactory.ValidationFailedCode);
        await _factory.RoleManagementService.DidNotReceive().UpdateRoleAsync(
            Arg.Any<Guid>(), Arg.Any<UpdateRoleInput>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [MemberData(nameof(RankFailures))]
    [InlineData("roles_system_role_rank_cannot_be_changed")]
    [InlineData("roles_rank_requires_verified_holders")]
    public async Task UpdateRole_RankRejected_Returns400WithCode(string errorCode)
    {
        var error = RankError(errorCode);
        var roleId = Guid.NewGuid();
        _factory.RoleManagementService.UpdateRoleAsync(roleId, Arg.Any<UpdateRoleInput>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(error));

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{roleId}", TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { Rank = 250 })));

        await ProblemDetailsAssert.MatchesAsync(response, 400, error);
    }

    /// <summary>The service failures a rank request can produce besides the system-role guard.</summary>
    public static TheoryData<string> RankFailures =>
        [ErrorMessages.Roles.RankInsufficient.Code, ErrorMessages.Roles.RankOutOfRange.Code];

    private static Error RankError(string code) => new[]
    {
        ErrorMessages.Roles.RankInsufficient,
        ErrorMessages.Roles.RankOutOfRange,
        ErrorMessages.Roles.SystemRoleRankCannotBeChanged,
        ErrorMessages.Roles.RankRequiresVerifiedHolders
    }.Single(e => e.Code == code);

    [Fact]
    public async Task UpdateRole_RankInsufficient_Returns400WithCode()
    {
        var roleId = Guid.NewGuid();
        _factory.RoleManagementService.UpdateRoleAsync(roleId, Arg.Any<UpdateRoleInput>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.Roles.RankInsufficient));

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{roleId}",
                TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { Name = "NewName" })));

        await ProblemDetailsAssert.MatchesAsync(response, 400, ErrorMessages.Roles.RankInsufficient);
    }

    [Fact]
    public async Task UpdateRole_TargetPermissionsUnheld_Returns403WithCode()
    {
        var roleId = Guid.NewGuid();
        _factory.RoleManagementService.UpdateRoleAsync(roleId, Arg.Any<UpdateRoleInput>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.Roles.TargetPermissionsUnheld, ErrorType.Forbidden));

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{roleId}",
                TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { Name = "NewName" })));

        await ProblemDetailsAssert.MatchesAsync(response, 403, ErrorMessages.Roles.TargetPermissionsUnheld);
    }

    [Fact]
    public async Task DeleteRole_WithPermission_Returns204()
    {
        var roleId = Guid.NewGuid();
        var callerId = Guid.NewGuid();
        _factory.RoleManagementService.DeleteRoleAsync(roleId, callerId, Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Delete($"/api/v1/admin/roles/{roleId}",
                TestAuth.WithUserAndPermissions(callerId, AppPermissions.PlatformRoles.Manage)));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task DeleteRole_TargetPermissionsUnheld_Returns403WithCode()
    {
        var roleId = Guid.NewGuid();
        _factory.RoleManagementService.DeleteRoleAsync(roleId, Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.Roles.TargetPermissionsUnheld, ErrorType.Forbidden));

        var response = await _client.SendAsync(
            Delete($"/api/v1/admin/roles/{roleId}", TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage)));

        await ProblemDetailsAssert.MatchesAsync(response, 403, ErrorMessages.Roles.TargetPermissionsUnheld);
    }

    [Fact]
    public async Task SetRolePermissions_RankInsufficient_Returns400WithCode()
    {
        var roleId = Guid.NewGuid();
        _factory.RoleManagementService.SetRolePermissionsAsync(roleId, Arg.Any<SetRolePermissionsInput>(),
                Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.Roles.RankInsufficient));

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{roleId}/permissions",
                TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { Permissions = new[] { "platform.users.view" } })));

        await ProblemDetailsAssert.MatchesAsync(response, 400, ErrorMessages.Roles.RankInsufficient);
    }

    [Fact]
    public async Task SetRolePermissions_PlatformPermissionNotAssignable_Returns400WithCode()
    {
        var roleId = Guid.NewGuid();
        _factory.RoleManagementService.SetRolePermissionsAsync(roleId, Arg.Any<SetRolePermissionsInput>(),
                Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.Roles.PlatformPermissionNotAssignable));

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{roleId}/permissions",
                TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { Permissions = new[] { AppPermissions.Jobs.View } })));

        await ProblemDetailsAssert.MatchesAsync(response, 400, ErrorMessages.Roles.PlatformPermissionNotAssignable);
    }

    [Fact]
    public async Task SetRolePermissions_PermissionsUpdateConflict_Returns400WithCode()
    {
        var roleId = Guid.NewGuid();
        _factory.RoleManagementService.SetRolePermissionsAsync(roleId,
                Arg.Is<SetRolePermissionsInput>(input => input.ExpectedPermissions != null && input.ExpectedPermissions.Count == 0),
                Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.Roles.PermissionsUpdateConflict));

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{roleId}/permissions",
                TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { Permissions = new[] { "platform.users.view" }, ExpectedPermissions = Array.Empty<string>() })));

        await ProblemDetailsAssert.MatchesAsync(response, 400, ErrorMessages.Roles.PermissionsUpdateConflict);
    }

    #endregion

    #region RolePlacement

    [Fact]
    public async Task GetRolePlacements_WithPermission_Returns200AndSerializesNamesAndNulls()
    {
        var roleId = Guid.NewGuid();
        var callerId = Guid.NewGuid();
        var anchorId = Guid.NewGuid();
        _factory.RoleManagementService.GetRolePlacementsAsync(roleId, callerId, Arg.Any<CancellationToken>())
            .Returns(Result<RolePlacementsOutput>.Success(new RolePlacementsOutput(roleId, 0,
            [
                new RolePlacementOptionOutput(anchorId, "Admin", RolePlacement.Above, false,
                    RolePlacementLockReason.AtOrAboveCallerRank, false, 0),
                new RolePlacementOptionOutput(anchorId, "Admin", RolePlacement.Below, true, null, false, 2),
                new RolePlacementOptionOutput(null, null, RolePlacement.NoAuthority, false,
                    RolePlacementLockReason.CurrentPosition, true, 0)
            ])));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/roles/{roleId}/placements",
                TestAuth.WithUserAndPermissions(callerId, AppPermissions.PlatformRoles.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<RolePlacementsResponse>();
        Assert.NotNull(body);
        Assert.Equal((roleId, 0), (body.RoleId, body.CurrentRank));
        Assert.Equal(
            [
                new RolePlacementOptionResponse(anchorId, "Admin", "Above", false, "AtOrAboveCallerRank", false, 0),
                new RolePlacementOptionResponse(anchorId, "Admin", "Below", true, null, false, 2),
                new RolePlacementOptionResponse(null, null, "NoAuthority", false, "CurrentPosition", true, 0)
            ],
            body.Options);
    }

    [Fact]
    public async Task GetRolePlacements_UnknownRole_Returns404WithCode()
    {
        _factory.RoleManagementService.GetRolePlacementsAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result<RolePlacementsOutput>.Failure(ErrorMessages.Roles.RoleNotFound, ErrorType.NotFound));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/roles/{Guid.NewGuid()}/placements", TestAuth.WithPermissions(AppPermissions.PlatformRoles.View)));

        await ProblemDetailsAssert.MatchesAsync(response, 404, ErrorMessages.Roles.RoleNotFound);
    }

    [Fact]
    public async Task GetRolePlacements_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Get($"/api/v1/admin/roles/{Guid.NewGuid()}/placements", TestAuth.User()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task GetRolePlacements_Unauthenticated_Returns401()
    {
        using var anonClient = _factory.CreateClient();

        var response = await anonClient.GetAsync($"/api/v1/admin/roles/{Guid.NewGuid()}/placements");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task SetRolePosition_WithPermission_Returns200AndPassesTheRequest()
    {
        var roleId = Guid.NewGuid();
        var callerId = Guid.NewGuid();
        var anchorId = Guid.NewGuid();
        var respacedId = Guid.NewGuid();
        _factory.RoleManagementService.SetRolePositionAsync(roleId,
                new SetRolePositionInput(anchorId, RolePlacement.Below), callerId, Arg.Any<CancellationToken>())
            .Returns(Result<RolePositionOutput>.Success(new RolePositionOutput(101, [respacedId])));

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{roleId}/position",
                TestAuth.WithUserAndPermissions(callerId, AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { AnchorRoleId = anchorId, Placement = "Below" })));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<RolePositionResponse>();
        Assert.NotNull(body);
        Assert.Equal(101, body.Rank);
        Assert.Equal([respacedId], body.RespacedRoleIds);
    }

    [Fact]
    public async Task SetRolePosition_NoAuthorityWithoutAnchor_ReachesTheService()
    {
        var roleId = Guid.NewGuid();
        _factory.RoleManagementService.SetRolePositionAsync(roleId, Arg.Any<SetRolePositionInput>(), Arg.Any<Guid>(),
                Arg.Any<CancellationToken>())
            .Returns(Result<RolePositionOutput>.Success(new RolePositionOutput(0, [])));

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{roleId}/position", TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { Placement = "NoAuthority" })));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await _factory.RoleManagementService.Received(1).SetRolePositionAsync(roleId,
            new SetRolePositionInput(null, RolePlacement.NoAuthority), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    public static TheoryData<string> InvalidPositionBodies => new()
    {
        """{"anchorRoleId":"3f2c9a8e-1d4b-4c55-9e1a-2b7d6c8f0a11"}""",
        """{"anchorRoleId":"3f2c9a8e-1d4b-4c55-9e1a-2b7d6c8f0a11","placement":"Sideways"}""",
        """{"anchorRoleId":"3f2c9a8e-1d4b-4c55-9e1a-2b7d6c8f0a11","placement":7}""",
        """{"placement":"Above"}""",
        """{"anchorRoleId":"00000000-0000-0000-0000-000000000000","placement":"SameAs"}""",
        """{"anchorRoleId":"3f2c9a8e-1d4b-4c55-9e1a-2b7d6c8f0a11","placement":"NoAuthority"}"""
    };

    [Theory]
    [MemberData(nameof(InvalidPositionBodies))]
    public async Task SetRolePosition_InvalidBody_Returns400ValidationFailed(string body)
    {
        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{Guid.NewGuid()}/position", TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage),
                new StringContent(body, System.Text.Encoding.UTF8, "application/json")));

        await ProblemDetailsAssert.HasCodeAsync(response, 400, ProblemFactory.ValidationFailedCode);
        await _factory.RoleManagementService.DidNotReceive().SetRolePositionAsync(Arg.Any<Guid>(),
            Arg.Any<SetRolePositionInput>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("SameAs")]
    [InlineData("Above")]
    [InlineData("Below")]
    public async Task SetRolePosition_AnchorIsTheMovedRole_Returns400ValidationFailed(string placement)
    {
        var roleId = Guid.NewGuid();

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{roleId}/position", TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { AnchorRoleId = roleId, Placement = placement })));

        await ProblemDetailsAssert.HasCodeAsync(response, 400, ProblemFactory.ValidationFailedCode);
        await _factory.RoleManagementService.DidNotReceive().SetRolePositionAsync(Arg.Any<Guid>(),
            Arg.Any<SetRolePositionInput>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    public static TheoryData<string> PositionFailures => new()
    {
        ErrorMessages.Roles.PositionAnchorNotFound.Code,
        ErrorMessages.Roles.PositionNoRoom.Code,
        ErrorMessages.Roles.PositionConflict.Code,
        ErrorMessages.Roles.RankInsufficient.Code,
        ErrorMessages.Roles.RankOutOfRange.Code,
        ErrorMessages.Roles.SystemRoleRankCannotBeChanged.Code,
        ErrorMessages.Roles.RankRequiresVerifiedHolders.Code
    };

    [Theory]
    [MemberData(nameof(PositionFailures))]
    public async Task SetRolePosition_Refused_Returns400WithCode(string errorCode)
    {
        var error = new[]
        {
            ErrorMessages.Roles.PositionAnchorNotFound, ErrorMessages.Roles.PositionNoRoom,
            ErrorMessages.Roles.PositionConflict, ErrorMessages.Roles.RankInsufficient,
            ErrorMessages.Roles.RankOutOfRange, ErrorMessages.Roles.SystemRoleRankCannotBeChanged,
            ErrorMessages.Roles.RankRequiresVerifiedHolders
        }.Single(e => e.Code == errorCode);
        _factory.RoleManagementService.SetRolePositionAsync(Arg.Any<Guid>(), Arg.Any<SetRolePositionInput>(),
                Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result<RolePositionOutput>.Failure(error));

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{Guid.NewGuid()}/position", TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { AnchorRoleId = Guid.NewGuid(), Placement = "Above" })));

        await ProblemDetailsAssert.MatchesAsync(response, 400, error);
    }

    [Fact]
    public async Task SetRolePosition_TargetPermissionsUnheld_Returns403WithCode()
    {
        _factory.RoleManagementService.SetRolePositionAsync(Arg.Any<Guid>(), Arg.Any<SetRolePositionInput>(),
                Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result<RolePositionOutput>.Failure(ErrorMessages.Roles.TargetPermissionsUnheld, ErrorType.Forbidden));

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{Guid.NewGuid()}/position", TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { AnchorRoleId = Guid.NewGuid(), Placement = "SameAs" })));

        await ProblemDetailsAssert.MatchesAsync(response, 403, ErrorMessages.Roles.TargetPermissionsUnheld);
    }

    [Fact]
    public async Task SetRolePosition_UnknownRole_Returns404WithCode()
    {
        _factory.RoleManagementService.SetRolePositionAsync(Arg.Any<Guid>(), Arg.Any<SetRolePositionInput>(),
                Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result<RolePositionOutput>.Failure(ErrorMessages.Roles.RoleNotFound, ErrorType.NotFound));

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{Guid.NewGuid()}/position", TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { Placement = "NoAuthority" })));

        await ProblemDetailsAssert.MatchesAsync(response, 404, ErrorMessages.Roles.RoleNotFound);
    }

    [Fact]
    public async Task SetRolePosition_WithOnlyRolesView_Returns403()
    {
        // The read model reports RolesManageNotHeld for every place; the move itself is refused here
        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{Guid.NewGuid()}/position", TestAuth.WithPermissions(AppPermissions.PlatformRoles.View),
                JsonContent.Create(new { Placement = "NoAuthority" })));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await _factory.RoleManagementService.DidNotReceive().SetRolePositionAsync(Arg.Any<Guid>(),
            Arg.Any<SetRolePositionInput>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetRolePosition_Unauthenticated_Returns401()
    {
        using var anonClient = _factory.CreateClient();

        var response = await anonClient.PutAsJsonAsync($"/api/v1/admin/roles/{Guid.NewGuid()}/position",
            new { Placement = "NoAuthority" });

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    #endregion

    #region Permissions

    [Fact]
    public async Task SetPermissions_WithPermission_Returns204()
    {
        var roleId = Guid.NewGuid();
        _factory.RoleManagementService.SetRolePermissionsAsync(
                roleId, Arg.Any<SetRolePermissionsInput>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{roleId}/permissions",
                TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage, AppPermissions.PlatformUsers.View),
                JsonContent.Create(new { Permissions = new[] { "platform.users.view" } })));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task SetPermissions_PassesCorrectCallerUserId()
    {
        var roleId = Guid.NewGuid();
        var expectedCallerId = Guid.Parse(TestAuthHandler.DefaultUserId);
        _factory.RoleManagementService.SetRolePermissionsAsync(
                roleId, Arg.Any<SetRolePermissionsInput>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{roleId}/permissions",
                TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage, AppPermissions.PlatformUsers.View),
                JsonContent.Create(new { Permissions = new[] { "platform.users.view" } })));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await _factory.RoleManagementService.Received(1).SetRolePermissionsAsync(
            roleId, Arg.Any<SetRolePermissionsInput>(),
            expectedCallerId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SetPermissions_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{Guid.NewGuid()}/permissions",
                TestAuth.User(),
                JsonContent.Create(new { Permissions = new[] { "platform.users.view" } })));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task SetPermissions_CallerLacksPermission_Returns403()
    {
        var roleId = Guid.NewGuid();
        _factory.RoleManagementService.SetRolePermissionsAsync(
                roleId, Arg.Any<SetRolePermissionsInput>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.Roles.CannotGrantUnheldPermission, ErrorType.Forbidden));

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{roleId}/permissions",
                TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { Permissions = new[] { "platform.users.view" } })));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, 403, ErrorMessages.Roles.CannotGrantUnheldPermission);
    }

    [Fact]
    public async Task SetPermissions_RoleNotFound_Returns404()
    {
        var roleId = Guid.NewGuid();
        _factory.RoleManagementService.SetRolePermissionsAsync(
                roleId, Arg.Any<SetRolePermissionsInput>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(ErrorMessages.Roles.RoleNotFound, ErrorType.NotFound));

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{roleId}/permissions",
                TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage),
                JsonContent.Create(new { Permissions = new[] { "platform.users.view" } })));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, 404, ErrorMessages.Roles.RoleNotFound);
    }

    [Fact]
    public async Task SetPermissions_Superuser_CanGrantAnyPermission_Returns204()
    {
        var roleId = Guid.NewGuid();
        _factory.RoleManagementService.SetRolePermissionsAsync(
                roleId, Arg.Any<SetRolePermissionsInput>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{roleId}/permissions",
                TestAuth.Superuser(),
                JsonContent.Create(new { Permissions = new[] { "platform.users.view", "platform.users.manage", "platform.roles.manage" } })));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task SetPermissions_CallerHoldsAllPermissions_Returns204()
    {
        var roleId = Guid.NewGuid();
        _factory.RoleManagementService.SetRolePermissionsAsync(
                roleId, Arg.Any<SetRolePermissionsInput>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Put($"/api/v1/admin/roles/{roleId}/permissions",
                TestAuth.WithPermissions(AppPermissions.PlatformRoles.Manage, AppPermissions.PlatformUsers.View),
                JsonContent.Create(new { Permissions = new[] { "platform.users.view" } })));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    [Fact]
    public async Task GetAllPermissions_WithPermission_Returns200()
    {
        _factory.RoleManagementService.GetAllPermissions()
            .Returns(new List<PermissionGroupOutput>
            {
                new("PlatformUsers", RoleScope.Platform, ["platform.users.view", "platform.users.manage"]),
                new("Jobs", RoleScope.Platform, ["jobs.view"])
            });

        var response = await _client.SendAsync(
            Get("/api/v1/admin/permissions", TestAuth.WithPermissions(AppPermissions.PlatformRoles.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<List<PermissionGroupResponse>>();
        Assert.NotNull(body);
        Assert.Equal(2, body.Count);
        Assert.Equal("PlatformUsers", body[0].Category);
        Assert.Equal("Platform", body[0].Scope);
        Assert.NotNull(body[0].Permissions);
        Assert.Contains("platform.users.view", body[0].Permissions);
        Assert.Equal("Jobs", body[1].Category);
        Assert.Equal("Platform", body[1].Scope);
    }

    [Fact]
    public async Task GetAllPermissions_WithoutPermission_Returns403()
    {
        var response = await _client.SendAsync(
            Get("/api/v1/admin/permissions", TestAuth.User()));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    #endregion

    #region GetUserAuditTrail

    [Fact]
    public async Task GetUserAuditTrail_WithPermission_Returns200()
    {
        var userId = Guid.NewGuid();
        var callerId = Guid.NewGuid();
        _factory.AdminService.GetUserAuditTrailAsync(callerId, userId, 1, 10, Arg.Any<CancellationToken>())
            .Returns(Result<AuditEventListOutput>.Success(new AuditEventListOutput([], 0, 1, 10)));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users/{userId}/audit?pageNumber=1&pageSize=10",
                TestAuth.WithUserAndPermissions(callerId, AppPermissions.PlatformUsers.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ListAuditEventsContract>();
        Assert.NotNull(body);
        Assert.Equal(0, body.TotalCount);
        Assert.Equal(1, body.PageNumber);
        Assert.Equal(10, body.PageSize);
    }

    [Theory]
    [InlineData("pageNumber=0&pageSize=10")]
    [InlineData("pageNumber=1&pageSize=0")]
    [InlineData("pageNumber=1&pageSize=101")]
    public async Task GetUserAuditTrail_InvalidPagination_Returns400ValidationFailed(string query)
    {
        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users/{Guid.NewGuid()}/audit?{query}", TestAuth.WithPermissions(AppPermissions.PlatformUsers.View)));

        await ProblemDetailsAssert.HasCodeAsync(response, 400, "validation_failed");
        await _factory.AdminService.DidNotReceiveWithAnyArgs()
            .GetUserAuditTrailAsync(default, default, default, default, default);
    }

    [Fact]
    public async Task GetUserAuditTrail_WithoutPermission_Returns403()
    {
        var userId = Guid.NewGuid();

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users/{userId}/audit?pageNumber=1&pageSize=10", TestAuth.User()));

        // AuditTrailCard shows its rank message only for the hierarchy code, so a permission
        // denial must carry a different one
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        await ProblemDetailsAssert.MatchesAsync(response, 403, ErrorMessages.Auth.InsufficientPermissions);
        await _factory.AdminService.DidNotReceive().GetUserAuditTrailAsync(
            Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<int>(), Arg.Any<int>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GetUserAuditTrail_Unauthenticated_Returns401()
    {
        var userId = Guid.NewGuid();
        using var anonClient = _factory.CreateClient();

        var response = await anonClient.GetAsync($"/api/v1/admin/users/{userId}/audit");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task GetUserAuditTrail_HierarchyInsufficient_Returns403WithCode()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.GetUserAuditTrailAsync(Arg.Any<Guid>(), userId, 1, 10, Arg.Any<CancellationToken>())
            .Returns(Result<AuditEventListOutput>.Failure(ErrorMessages.Admin.HierarchyInsufficient, ErrorType.Forbidden));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users/{userId}/audit?pageNumber=1&pageSize=10",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.View)));

        await ProblemDetailsAssert.MatchesAsync(response, 403, ErrorMessages.Admin.HierarchyInsufficient);
    }

    [Fact]
    public async Task GetUserAuditTrail_UnknownUser_Returns404WithCode()
    {
        var userId = Guid.NewGuid();
        _factory.AdminService.GetUserAuditTrailAsync(Arg.Any<Guid>(), userId, 1, 10, Arg.Any<CancellationToken>())
            .Returns(Result<AuditEventListOutput>.Failure(ErrorMessages.Admin.UserNotFound, ErrorType.NotFound));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users/{userId}/audit?pageNumber=1&pageSize=10", TestAuth.Superuser()));

        await ProblemDetailsAssert.MatchesAsync(response, 404, ErrorMessages.Admin.UserNotFound);
    }

    [Fact]
    public async Task GetUserAuditTrail_WithEvents_ReturnsItems()
    {
        var userId = Guid.NewGuid();
        var events = new List<AuditEventOutput>
        {
            new(Guid.NewGuid(), userId, "LoginSuccess", null, null, null, DateTime.UtcNow),
            new(Guid.NewGuid(), Guid.NewGuid(), "AdminLockUser", "User", userId, null, DateTime.UtcNow)
        };
        _factory.AdminService.GetUserAuditTrailAsync(Arg.Any<Guid>(), userId, 1, 10, Arg.Any<CancellationToken>())
            .Returns(Result<AuditEventListOutput>.Success(new AuditEventListOutput(events, 2, 1, 10)));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users/{userId}/audit?pageNumber=1&pageSize=10",
                TestAuth.WithPermissions(AppPermissions.PlatformUsers.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ListAuditEventsContract>();
        Assert.NotNull(body);
        Assert.Equal(2, body.Items.Count);
        Assert.Equal(2, body.TotalCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetUserAuditTrail_FreeTextReason_VisibleOnlyWithViewPii(bool canViewPii)
    {
        const string reason = """{"reason":"contact john.doe@corp.com"}""";
        const string role = """{"role":"Admin"}""";
        var userId = Guid.NewGuid();
        var events = new List<AuditEventOutput>
        {
            new(Guid.NewGuid(), Guid.NewGuid(), AuditActions.AdminDisableTwoFactor, "User", userId, reason, DateTime.UtcNow),
            new(Guid.NewGuid(), Guid.NewGuid(), AuditActions.AdminAssignRole, "User", userId, role, DateTime.UtcNow)
        };
        _factory.AdminService.GetUserAuditTrailAsync(Arg.Any<Guid>(), userId, 1, 10, Arg.Any<CancellationToken>())
            .Returns(Result<AuditEventListOutput>.Success(new AuditEventListOutput(events, 2, 1, 10)));
        string[] permissions = canViewPii
            ? [AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.ViewPii]
            : [AppPermissions.PlatformUsers.View];

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users/{userId}/audit?pageNumber=1&pageSize=10",
                TestAuth.WithPermissions(permissions)));

        var body = await response.Content.ReadFromJsonAsync<ListAuditEventsContract>();
        Assert.NotNull(body);
        Assert.Equal(canViewPii ? reason : null, body.Items[0].Metadata);
        Assert.Equal(AuditActions.AdminDisableTwoFactor, body.Items[0].Action);
        Assert.Equal(role, body.Items[1].Metadata);
    }

    [Fact]
    public async Task GetUserAuditTrail_OwnTrailWithoutViewPii_KeepsFreeTextReason()
    {
        const string reason = """{"reason":"Lost phone"}""";
        var userId = Guid.NewGuid();
        var events = new List<AuditEventOutput>
        {
            new(Guid.NewGuid(), Guid.NewGuid(), AuditActions.AdminDisableTwoFactor, "User", userId, reason, DateTime.UtcNow)
        };
        _factory.AdminService.GetUserAuditTrailAsync(userId, userId, 1, 10, Arg.Any<CancellationToken>())
            .Returns(Result<AuditEventListOutput>.Success(new AuditEventListOutput(events, 1, 1, 10)));

        var response = await _client.SendAsync(
            Get($"/api/v1/admin/users/{userId}/audit?pageNumber=1&pageSize=10",
                TestAuth.WithUserAndPermissions(userId, AppPermissions.PlatformUsers.View)));

        var body = await response.Content.ReadFromJsonAsync<ListAuditEventsContract>();
        Assert.NotNull(body);
        Assert.Equal(reason, Assert.Single(body.Items).Metadata);
    }

    #endregion
}
