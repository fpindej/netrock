using System.Net;
using System.Net.Http.Json;
using MyProject.Api.Tests.Contracts;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Features.Admin.Dtos;
using MyProject.Application.Identity.Constants;
using MyProject.Shared;

namespace MyProject.Api.Tests.Controllers;

public class PlatformOperatorsControllerTests : IClassFixture<CustomWebApplicationFactory>, IDisposable
{
    private const string LocksUrl = "/api/v1/admin/platform-operators/locks";

    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public PlatformOperatorsControllerTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _factory.ResetMocks();
        _client = factory.CreateClient();
    }

    public void Dispose() => _client.Dispose();

    private static string RecoverUrl(Guid userId, Guid lockId) =>
        $"/api/v1/admin/platform-operators/{userId}/locks/{lockId}/recover";

    private static HttpRequestMessage Request(HttpMethod method, string url, string auth)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("Authorization", auth);
        return request;
    }

    [Fact]
    public async Task ListLockedOperators_Operator_Returns200WithTheFrozenContract()
    {
        var output = new LockedPlatformOperatorOutput(Guid.NewGuid(), Guid.NewGuid(),
            new DateTime(2025, 1, 15, 12, 0, 0, DateTimeKind.Utc));
        _factory.PlatformOperatorRecoveryService.GetLockedOperatorsAsync(Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<LockedPlatformOperatorOutput>>.Success([output]));

        var response = await _client.SendAsync(Request(HttpMethod.Get, LocksUrl, TestAuth.Superuser()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<List<LockedPlatformOperatorResponse>>();
        Assert.Equal([new LockedPlatformOperatorResponse(output.UserId, output.LockId, output.LockedAt)], body);
    }

    [Fact]
    public async Task ListLockedOperators_StaleProof_Returns403ProblemDetails()
    {
        _factory.PlatformOperatorRecoveryService.GetLockedOperatorsAsync(Arg.Any<CancellationToken>())
            .Returns(Result<IReadOnlyList<LockedPlatformOperatorOutput>>.Failure(
                ErrorMessages.OperatorRecovery.ReauthenticationRequired, ErrorType.Forbidden));

        var response = await _client.SendAsync(Request(HttpMethod.Get, LocksUrl, TestAuth.Superuser()));

        await ProblemDetailsAssert.MatchesAsync(response, 403, ErrorMessages.OperatorRecovery.ReauthenticationRequired);
    }

    [Fact]
    public async Task RecoverOperator_Success_Returns204AndPassesOnlyTheRouteValues()
    {
        var userId = Guid.NewGuid();
        var lockId = Guid.NewGuid();
        _factory.PlatformOperatorRecoveryService.RecoverAsync(userId, lockId, Arg.Any<CancellationToken>())
            .Returns(Result.Success());

        var response = await _client.SendAsync(
            Request(HttpMethod.Post, RecoverUrl(userId, lockId), TestAuth.Superuser()));

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        await _factory.PlatformOperatorRecoveryService.Received(1)
            .RecoverAsync(userId, lockId, Arg.Any<CancellationToken>());
    }

    [Theory]
    [MemberData(nameof(RecoveryFailures))]
    public async Task RecoverOperator_Failure_ReturnsProblemDetails(string code, ErrorType errorType, int status)
    {
        var error = new[]
        {
            ErrorMessages.OperatorRecovery.SelfAction, ErrorMessages.OperatorRecovery.NotEligible,
            ErrorMessages.OperatorRecovery.ReauthenticationRequired, ErrorMessages.OperatorRecovery.LockNotFound,
            ErrorMessages.Admin.AccountChangeBusy, ErrorMessages.Auth.NotAuthenticated
        }.Single(e => e.Code == code);
        _factory.PlatformOperatorRecoveryService.RecoverAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(Result.Failure(error, errorType));

        var response = await _client.SendAsync(
            Request(HttpMethod.Post, RecoverUrl(Guid.NewGuid(), Guid.NewGuid()), TestAuth.Superuser()));

        await ProblemDetailsAssert.MatchesAsync(response, status, error);
    }

    public static TheoryData<string, ErrorType, int> RecoveryFailures() => new()
    {
        { ErrorMessages.OperatorRecovery.SelfAction.Code, ErrorType.Validation, 400 },
        { ErrorMessages.OperatorRecovery.NotEligible.Code, ErrorType.Forbidden, 403 },
        { ErrorMessages.OperatorRecovery.ReauthenticationRequired.Code, ErrorType.Forbidden, 403 },
        { ErrorMessages.OperatorRecovery.LockNotFound.Code, ErrorType.NotFound, 404 },
        { ErrorMessages.Admin.AccountChangeBusy.Code, ErrorType.Conflict, 409 },
        { ErrorMessages.Auth.NotAuthenticated.Code, ErrorType.Unauthorized, 401 }
    };

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task Endpoints_WithoutThePlatformPermission_Return403AndNeverReachTheService(string method)
    {
        // Users.Manage alone is the ordinary unlock permission; it grants no recovery
        var url = method == "GET" ? LocksUrl : RecoverUrl(Guid.NewGuid(), Guid.NewGuid());
        var response = await _client.SendAsync(Request(new HttpMethod(method), url,
            TestAuth.Admin(AppPermissions.Users.Manage, AppPermissions.Users.View)));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Empty(_factory.PlatformOperatorRecoveryService.ReceivedCalls());
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task Endpoints_Unauthenticated_Return401(string method)
    {
        var url = method == "GET" ? LocksUrl : RecoverUrl(Guid.NewGuid(), Guid.NewGuid());
        var response = await _client.SendAsync(new HttpRequestMessage(new HttpMethod(method), url));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(_factory.PlatformOperatorRecoveryService.ReceivedCalls());
    }
}
