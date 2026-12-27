using System.Net;
using System.Net.Http.Json;
using MyProject.Api.Tests.Contracts;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Features.Audit;
using MyProject.Application.Features.Audit.Dtos;
using MyProject.Application.Identity.Constants;
using MyProject.Shared;

namespace MyProject.Api.Tests.Controllers;

public class AuditControllerTests : IClassFixture<CustomWebApplicationFactory>, IDisposable
{
    private const string Url = "/api/v1/admin/audit";

    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public AuditControllerTests(CustomWebApplicationFactory factory)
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

    private void ReturnsEvents(params AuditEventOutput[] events) =>
        _factory.AuditService.ListAuditEventsAsync(Arg.Any<AuditEventFilterInput>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var input = call.Arg<AuditEventFilterInput>();
                return new AuditEventListOutput(events, events.Length, input.PageNumber, input.PageSize);
            });

    [Fact]
    public async Task SearchAuditEvents_WithPermission_Returns200()
    {
        var eventId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var createdAt = new DateTime(2026, 3, 1, 8, 30, 0, DateTimeKind.Utc);
        ReturnsEvents(new AuditEventOutput(eventId, actorId, AuditActions.AdminCreateRole, AuditTargetTypes.Role,
            Guid.NewGuid(), """{"role":"Support"}""", createdAt));

        var response = await _client.SendAsync(
            Get($"{Url}?pageNumber=1&pageSize=10", TestAuth.WithPermissions(AppPermissions.Audit.View)));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<ListAuditEventsContract>();
        Assert.NotNull(body);
        var item = Assert.Single(body.Items);
        Assert.Equal(eventId, item.Id);
        Assert.Equal(actorId, item.UserId);
        Assert.Equal(AuditActions.AdminCreateRole, item.Action);
        Assert.Equal("""{"role":"Support"}""", item.Metadata);
        Assert.Equal(createdAt, item.CreatedAt);
        Assert.Equal(1, body.TotalCount);
        Assert.Equal(1, body.PageNumber);
        Assert.Equal(10, body.PageSize);
    }

    [Fact]
    public async Task SearchAuditEvents_AllFilters_PassedToServiceAsUtc()
    {
        ReturnsEvents();
        var actorId = Guid.NewGuid();
        var targetId = Guid.NewGuid();
        var query = $"actorUserId={actorId}&action={AuditActions.AdminSetRolePermissions}" +
                    $"&targetEntityType={AuditTargetTypes.Role}&targetEntityId={targetId}" +
                    "&from=2026-01-01T02:00:00%2B02:00&to=2026-01-31T23:59:59.999999Z&pageNumber=3&pageSize=25";

        var response = await _client.SendAsync(Get($"{Url}?{query}", TestAuth.Superuser()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await _factory.AuditService.Received(1).ListAuditEventsAsync(
            Arg.Is<AuditEventFilterInput>(i =>
                i.ActorUserId == actorId
                && i.Action == AuditActions.AdminSetRolePermissions
                && i.TargetEntityType == AuditTargetTypes.Role
                && i.TargetEntityId == targetId
                && i.From == new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                && i.From.Value.Kind == DateTimeKind.Utc
                && i.To == new DateTime(2026, 1, 31, 23, 59, 59, DateTimeKind.Utc).AddTicks(9_999_990)
                && i.To.Value.Kind == DateTimeKind.Utc
                && i.PageNumber == 3
                && i.PageSize == 25),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SearchAuditEvents_AcceptsOfflineWorkspaceTransition()
    {
        ReturnsEvents();
        var response = await _client.SendAsync(Get($"{Url}?action=AdminEnableMultipleWorkspaces", TestAuth.Superuser()));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await _factory.AuditService.Received(1).ListAuditEventsAsync(
            Arg.Is<AuditEventFilterInput>(i => i.Action == AuditActions.AdminEnableMultipleWorkspaces),
            Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SearchAuditEvents_NoFilters_PassesNulls()
    {
        ReturnsEvents();

        await _client.SendAsync(Get(Url, TestAuth.WithPermissions(AppPermissions.Audit.View)));

        await _factory.AuditService.Received(1).ListAuditEventsAsync(
            Arg.Is<AuditEventFilterInput>(i =>
                i.ActorUserId == null && i.Action == null && i.TargetEntityType == null
                && i.TargetEntityId == null && i.From == null && i.To == null
                && i.PageNumber == 1 && i.PageSize == 10),
            Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData("from=2026-02-01T00:00:00Z&to=2026-01-01T00:00:00Z")]
    [InlineData("action=NotAnAction")]
    [InlineData("action=loginsuccess")]
    [InlineData("targetEntityType=Job")]
    [InlineData("pageNumber=0")]
    [InlineData("pageSize=101")]
    public async Task SearchAuditEvents_InvalidFilter_Returns400ValidationFailed(string query)
    {
        var response = await _client.SendAsync(
            Get($"{Url}?{query}", TestAuth.WithPermissions(AppPermissions.Audit.View)));

        await ProblemDetailsAssert.HasCodeAsync(response, 400, "validation_failed");
        await _factory.AuditService.DidNotReceive().ListAuditEventsAsync(
            Arg.Any<AuditEventFilterInput>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SearchAuditEvents_WithoutPermission_Returns403()
    {
        // platform.users.view reaches a single user's trail only, never the whole log
        var response = await _client.SendAsync(
            Get(Url, TestAuth.Admin(AppPermissions.PlatformUsers.View, AppPermissions.PlatformUsers.ViewPii)));

        await ProblemDetailsAssert.MatchesAsync(response, 403, ErrorMessages.Auth.InsufficientPermissions);
        await _factory.AuditService.DidNotReceive().ListAuditEventsAsync(
            Arg.Any<AuditEventFilterInput>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SearchAuditEvents_Unauthenticated_Returns401()
    {
        var response = await _client.GetAsync(Url);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        await _factory.AuditService.DidNotReceive().ListAuditEventsAsync(
            Arg.Any<AuditEventFilterInput>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SearchAuditEvents_FreeTextReason_VisibleOnlyWithViewPii(bool canViewPii)
    {
        const string reason = """{"reason":"contact john.doe@corp.com"}""";
        const string role = """{"role":"Admin"}""";
        var callerId = Guid.NewGuid();
        // The caller's own action is masked too: the log has no self exemption
        ReturnsEvents(
            new AuditEventOutput(Guid.NewGuid(), callerId, AuditActions.AdminDisableTwoFactor, AuditTargetTypes.User,
                Guid.NewGuid(), reason, DateTime.UtcNow),
            new AuditEventOutput(Guid.NewGuid(), callerId, AuditActions.AdminAssignRole, AuditTargetTypes.User,
                Guid.NewGuid(), role, DateTime.UtcNow));
        string[] permissions = canViewPii
            ? [AppPermissions.Audit.View, AppPermissions.PlatformUsers.ViewPii]
            : [AppPermissions.Audit.View];

        var response = await _client.SendAsync(
            Get(Url, TestAuth.WithUserAndPermissions(callerId, permissions)));

        var body = await response.Content.ReadFromJsonAsync<ListAuditEventsContract>();
        Assert.NotNull(body);
        Assert.Equal(canViewPii ? reason : null, body.Items[0].Metadata);
        Assert.Equal(AuditActions.AdminDisableTwoFactor, body.Items[0].Action);
        Assert.Equal(role, body.Items[1].Metadata);
    }
}
