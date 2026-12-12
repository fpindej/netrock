using MyProject.Application.Identity;
using MyProject.Application.Tenancy;
using MyProject.Infrastructure.Logging;
using Serilog;
using Serilog.Context;

namespace MyProject.WebApi.Middlewares;

/// <summary>
/// Tags the logs of every request that reaches authentication with who it acts for:
/// <see cref="LogPropertyNames.ActorScope"/> (<see cref="ActorScopes.User"/> or
/// <see cref="ActorScopes.Anonymous"/>) and, on authenticated requests only,
/// <see cref="LogPropertyNames.UserId"/>.
/// </summary>
/// <remarks>
/// <para>
/// Registered right after <c>UseAuthentication</c>, so the user is known, and before rate limiting and
/// authorization, so their rejections are tagged too. Requests that end before authentication, such as the
/// HTTPS redirect, are not tagged. <c>UseSerilogRequestLogging</c> runs earlier in the pipeline, so each
/// property is set twice: on the <see cref="IDiagnosticContext"/>, which the request-completion event reads,
/// and on the Serilog <see cref="LogContext"/> for every event written further down the pipeline in the
/// request's async flow.
/// </para>
/// <para>
/// Events written upstream of this middleware do not carry them. One of those is the error that
/// <see cref="ExceptionHandlingMiddleware"/> logs for an unhandled exception as the pipeline unwinds; that
/// middleware also attaches the exception to the completion event, which is tagged and shares the request
/// id and trace id. Events written outside the request's async flow do not carry them either: on a cache
/// miss, HybridCache runs the fetch (the current user, OAuth provider credentials) outside that flow, so
/// its events, such as a failed database query, have neither the tags nor the request's id and trace id.
/// </para>
/// <para>
/// PII: the user id is the only identity value logged. Never the email or the username (the JWT carries
/// the username in <c>unique_name</c>), and nothing else from the claims.
/// </para>
/// <para>
/// A message template that names its own <c>{UserId}</c> keeps its value, because Serilog never
/// overwrites event properties with context properties. Templates name <c>{UserId}</c> only for the
/// actor and <c>{TargetUserId}</c> for any other user the event is about, such as the target of an admin
/// action or the account of an anonymous flow; the audit service names its recorded user <c>{AuditUserId}</c>.
/// See <see cref="LogPropertyNames.UserId"/>.
/// </para>
/// <para>
/// Multitenancy seam: no tenant property is logged. Requests run in <see cref="TenantScope.SingleTenant"/>
/// and nothing produces <see cref="TenantScopeKind.Tenant"/> yet. When the tenancy epic does, the tenant
/// id is tagged here, next to the user id and only for that kind.
/// </para>
/// </remarks>
public class RequestLogEnrichmentMiddleware(RequestDelegate next, IDiagnosticContext diagnosticContext)
{
    /// <summary>
    /// Tags the request with its actor, then runs the rest of the pipeline inside those log properties.
    /// </summary>
    public async Task Invoke(HttpContext context, IUserContext userContext)
    {
        var userId = userContext.UserId;
        var actorScope = userId is null ? ActorScopes.Anonymous : ActorScopes.User;

        using var actorScopeTag = Tag(LogPropertyNames.ActorScope, actorScope);
        using var userIdTag = userId is { } id ? Tag(LogPropertyNames.UserId, id) : null;

        await next(context);
    }

    /// <summary>
    /// Adds a property to the request-completion event and, until the returned handle is disposed, to
    /// every event written in the request's async flow.
    /// </summary>
    private IDisposable Tag(string name, object value)
    {
        diagnosticContext.Set(name, value);
        return LogContext.PushProperty(name, value);
    }
}
