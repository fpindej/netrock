using System.Globalization;
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MyProject.Api.Tests.Fixtures;
using MyProject.Application.Features.Authentication.Dtos;
using MyProject.Shared;
using NSubstitute.ExceptionExtensions;

namespace MyProject.Api.Tests.Middlewares;

/// <summary>
/// Integration tests for <see cref="WebApi.Middlewares.RequestLogEnrichmentMiddleware"/> against the
/// application's real Serilog configuration: the request-completion event and the logs written during a
/// request say who the request acts for, also when the rate limiter or authorization rejects the request
/// or it fails with an unhandled exception, and no event carries the email, the username or the query
/// string.
/// </summary>
public class RequestLogEnrichmentMiddlewareTests : IClassFixture<LogCaptureWebApplicationFactory>, IDisposable
{
    // Frozen copies of the log contract (LogPropertyNames, ActorScopes). Log queries, dashboards and
    // alerts filter on these strings, so the tests pin the literals instead of reusing the constants.
    private const string UserIdProperty = "UserId";
    private const string ActorScopeProperty = "ActorScope";

    private const string CompletionCategory = "Serilog.AspNetCore.RequestLoggingMiddleware";
    private const string ProbeCategory = "RequestLogEnrichmentProbe";

    private const string CurrentUserPath = "/api/users/me";
    private const string AdminUsersPath = "/api/v1/admin/users";
    private const string ProvidersPath = "/api/auth/external/providers";

    private const string Email = "log.enrichment.probe@example.com";
    private const string UserName = "log-enrichment-probe-username";

    private readonly LogCaptureWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly ILogger _probeLogger;

    public RequestLogEnrichmentMiddlewareTests(LogCaptureWebApplicationFactory factory)
    {
        _factory = factory;
        _factory.ResetMocks();
        _client = factory.CreateClient();
        _probeLogger = factory.Services.GetRequiredService<ILoggerFactory>().CreateLogger(ProbeCategory);
        _factory.Logs.Clear();
    }

    public void Dispose() => _client.Dispose();

    [Fact]
    public async Task AuthenticatedRequest_TagsCompletionEventAndRequestLogsWithTheUser()
    {
        var userId = Guid.NewGuid();
        ArrangeCurrentUserWithProbe(userId);

        var response = await _client.SendAsync(GetCurrentUser(userId));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertTaggedAsUser(CompletionEvent(CurrentUserPath, HttpStatusCode.OK), userId);
        AssertTaggedAsUser(ProbeEvent(), userId);
    }

    [Fact]
    public async Task AuthenticatedRequest_NoEventCarriesTheEmailOrTheUserName()
    {
        var userId = Guid.NewGuid();
        ArrangeCurrentUserWithProbe(userId);

        var response = await _client.SendAsync(GetCurrentUser(userId));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // Both tagged events were captured, so the scan below cannot pass on an empty capture.
        AssertTaggedAsUser(CompletionEvent(CurrentUserPath, HttpStatusCode.OK), userId);
        AssertTaggedAsUser(ProbeEvent(), userId);
        AssertNoEventCarriesTheEmailOrTheUserName();
    }

    [Fact]
    public async Task AdminUserSearch_NoEventCarriesTheSearchTerm()
    {
        // The admin user search matches usernames and names, so its query string carries PII. The caller
        // holds no permissions: authorization rejects the request, and its completion event still records
        // the path. The test host sets the raw request target as Kestrel does, so a completion event
        // configured to include the query string would include it here too.
        var userId = Guid.NewGuid();

        var response = await _client.SendAsync(GetAdminUsers(userId, $"?search={UserName}"));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        // The completion event was captured, so the scan below cannot pass on an empty capture.
        AssertTaggedAsUser(CompletionEvent(AdminUsersPath, HttpStatusCode.Forbidden), userId);
        AssertNoEventCarriesTheEmailOrTheUserName();
    }

    [Fact]
    public async Task AnonymousRequest_TagsAnonymousScopeWithoutUserId()
    {
        _factory.ExternalAuthService.GetAvailableProvidersAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                WriteProbe();
                return (IReadOnlyList<ExternalProviderInfo>)[];
            });

        var response = await _client.GetAsync(ProvidersPath);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        AssertTaggedAsAnonymous(CompletionEvent(ProvidersPath, HttpStatusCode.OK));
        AssertTaggedAsAnonymous(ProbeEvent());
    }

    [Fact]
    public async Task ForbiddenRequest_CompletionEventCarriesTheUser()
    {
        // Pins the middleware ahead of authorization: a request it rejects is still attributed.
        var userId = Guid.NewGuid();

        var response = await _client.SendAsync(GetAdminUsers(userId));

        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        AssertTaggedAsUser(CompletionEvent(AdminUsersPath, HttpStatusCode.Forbidden), userId);
    }

    [Fact]
    public async Task RateLimitedRequest_CompletionEventCarriesTheUser()
    {
        // Pins the middleware ahead of the rate limiter: a request it rejects is still attributed. The
        // global limit drops to one permit on a separate host, so the other tests keep their permits.
        await using var limitedFactory = _factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["RateLimiting:Global:PermitLimit"] = "1",
                    ["RateLimiting:Global:Window"] = "01:00:00",
                    ["RateLimiting:Global:QueueLimit"] = "0"
                })));
        using var limitedClient = limitedFactory.CreateClient();
        _factory.Logs.Clear();
        var userId = Guid.NewGuid();

        // Both requests fall in the user's partition, so the first one takes its only permit.
        var allowed = await limitedClient.SendAsync(GetAdminUsers(userId));
        var rejected = await limitedClient.SendAsync(GetAdminUsers(userId));

        Assert.Equal(HttpStatusCode.Forbidden, allowed.StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
        AssertTaggedAsUser(CompletionEvent(AdminUsersPath, HttpStatusCode.TooManyRequests), userId);
    }

    [Fact]
    public async Task UnhandledException_CompletionEventCarriesTheUserAndTheException()
    {
        // ExceptionHandlingMiddleware logs the exception upstream of the enrichment, outside its log
        // context, so it also attaches the exception to the completion event: the stack trace and the
        // actor of a 500 end up on one record.
        var userId = Guid.NewGuid();
        var failure = new InvalidOperationException("Log enrichment probe failure");
        _factory.UserService.GetCurrentUserAsync(Arg.Any<CancellationToken>()).ThrowsAsync(failure);

        var response = await _client.SendAsync(GetCurrentUser(userId));

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        var completion = CompletionEvent(CurrentUserPath, HttpStatusCode.InternalServerError);
        AssertTaggedAsUser(completion, userId);
        Assert.Same(failure, completion.Exception);
    }

    private static HttpRequestMessage GetCurrentUser(Guid userId)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, CurrentUserPath);
        request.Headers.Add("Authorization", $"Test userId={userId} email={Email} userName={UserName}");
        return request;
    }

    /// <summary>
    /// A request that authorization rejects with 403: the user holds no permissions. The user name is
    /// unique to the user, and the global rate limiter partitions by user name, so the user gets a
    /// rate-limit partition of its own. <paramref name="query"/> is sent after the path as is.
    /// </summary>
    private static HttpRequestMessage GetAdminUsers(Guid userId, string query = "")
    {
        var request = new HttpRequestMessage(HttpMethod.Get, AdminUsersPath + query);
        request.Headers.Add("Authorization", $"Test userId={userId} userName=log-enrichment-{userId}");
        return request;
    }

    /// <summary>
    /// Makes the mocked current-user lookup write a log event from inside the request, the way a real
    /// service would. The message names no properties, so any tag on it comes from the log context.
    /// </summary>
    private void ArrangeCurrentUserWithProbe(Guid userId)
    {
        _factory.UserService.GetCurrentUserAsync(Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                WriteProbe();
                return Result<UserOutput>.Success(new UserOutput(
                    userId, Email, null, null, null, null, false, ["User"], []));
            });
    }

    private void WriteProbe() => _probeLogger.LogInformation("Probe event written during the request");

    /// <summary>
    /// The single request-completion event with <paramref name="statusCode"/>, after asserting that its
    /// <c>RequestPath</c> is exactly <paramref name="path"/>, without a query string.
    /// </summary>
    private CapturedLogEvent CompletionEvent(string path, HttpStatusCode statusCode)
    {
        var completion = Assert.Single(_factory.Logs.Events, e =>
            e.Category == CompletionCategory
            && Equals(e.Properties.GetValueOrDefault("StatusCode"), (int)statusCode));
        Assert.Equal(path, Property<string>(completion, "RequestPath"));
        return completion;
    }

    private CapturedLogEvent ProbeEvent() =>
        Assert.Single(_factory.Logs.Events, e => e.Category == ProbeCategory);

    private static void AssertTaggedAsUser(CapturedLogEvent logEvent, Guid userId)
    {
        Assert.Equal("user", Property<string>(logEvent, ActorScopeProperty));
        Assert.Equal(userId, Property<Guid>(logEvent, UserIdProperty));
    }

    private static void AssertTaggedAsAnonymous(CapturedLogEvent logEvent)
    {
        Assert.Equal("anonymous", Property<string>(logEvent, ActorScopeProperty));
        Assert.DoesNotContain(UserIdProperty, logEvent.Properties.Keys);
    }

    private static T Property<T>(CapturedLogEvent logEvent, string name) =>
        Assert.IsType<T>(Assert.Contains(name, logEvent.Properties));

    /// <summary>
    /// Scans the rendered message and every property value of every captured event for the email and
    /// the username.
    /// </summary>
    private void AssertNoEventCarriesTheEmailOrTheUserName() =>
        Assert.All(_factory.Logs.Events.SelectMany(RenderedTexts), text =>
        {
            Assert.DoesNotContain(Email, text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(UserName, text, StringComparison.OrdinalIgnoreCase);
        });

    /// <summary>
    /// The rendered message and every property value of an event, structured values rendered with
    /// their nested content.
    /// </summary>
    private static IEnumerable<string> RenderedTexts(CapturedLogEvent logEvent) =>
        logEvent.Properties.Values
            .Select(value => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty)
            .Append(logEvent.Message);
}
